namespace ProfileService;

public sealed partial class ProfileWorkerService(ILogger<ProfileWorkerService> logger) : BackgroundService
{
	private static readonly object _killLock = new();
	private static CancellationTokenSource? _killCts;

	private static ClientConfig Cfg => Config.Data;
	private static string Host { get; } = Environment.MachineName;

	private static string? Disabled { get; set; }
	private static long _lastTickMs = Environment.TickCount64;
	private static long _lastSaveMs;
	private static string? LastUser { get; set; }
	private static long _nextConfigReloadMs;
	private static long _nextUpdateCheckMs = Environment.TickCount64 + 60_000L;

	public static bool KillRunning
	{
		get
		{
			lock (_killLock) return _killCts is not null;
		}
	}

	[LoggerMessage(Level = LogLevel.Error, Message = "Error in ProfileWorkerService loop.")]
	private static partial void LogWorkerError(ILogger logger, Exception ex);

	[LoggerMessage(Level = LogLevel.Information, Message = "Unlocked configured local user '{Username}' after service start.")]
	private static partial void LogUserUnlocked(ILogger logger, string username);

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "log"));
		try
		{
			await UnlockConfiguredUsersAsync(stoppingToken).ConfigureAwait(false);

			while (!stoppingToken.IsCancellationRequested)
			{
				try
				{
					await ProcessActiveTimeAsync(stoppingToken).ConfigureAwait(false);
				}
				catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
				{
					break;
				}
				catch (Exception ex)
				{
					LogWorkerError(logger, ex);
				}

				int waitSec = Math.Max(1, Cfg.WorkerWait);
				await Task.Delay(TimeSpan.FromSeconds(waitSec), stoppingToken).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
		finally
		{
			KillStop();
			SessionManager.CancelAll();
			try { Sessions.Users?.Save(); } catch { }
		}
	}

	private async Task UnlockConfiguredUsersAsync(CancellationToken stoppingToken)
	{
		try
		{
			await Config.ReloadAsync(stoppingToken).ConfigureAwait(false);
			_nextConfigReloadMs = Environment.TickCount64 + (Math.Max(5, Cfg.ConfigReload) * 1000L);

			foreach (var username in Cfg.Users.Keys)
			{
				if (SessionManager.EnableUser(username))
				{
					LogUserUnlocked(logger, username);
				}
			}
		}
		catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception ex)
		{
			LogWorkerError(logger, ex);
		}
	}

	private async Task ProcessActiveTimeAsync(CancellationToken stoppingToken)
	{
		long nowMs = Environment.TickCount64;
		bool dirty = false;
		bool saveNow = false;

		try
		{
			var sess = await Sessions.GetAsync(stoppingToken).ConfigureAwait(false);

			// Reload config periodically using monotonic clock
			if (nowMs >= _nextConfigReloadMs)
			{
				string prevServiceVer = Cfg.ServiceVersion;
				string prevToastVer = Cfg.ToastVersion;
				_nextConfigReloadMs = nowMs + (Math.Max(5, Cfg.ConfigReload) * 1000L);
				await Config.ReloadAsync(stoppingToken).ConfigureAwait(false);
				if (Cfg.ServiceVersion != prevServiceVer || Cfg.ToastVersion != prevToastVer)
				{
					_nextUpdateCheckMs = nowMs;
				}
			}

			if (Cfg.AutoUpdate && !KillRunning && nowMs >= _nextUpdateCheckMs)
			{
				_nextUpdateCheckMs = nowMs + (Math.Max(30, Cfg.UpdateCheck) * 1000L);
				_ = SelfUpdater.CheckAndApplyAsync(logger, stoppingToken);
			}

			var onl = SessionManager.GetActive();

			if (!string.IsNullOrEmpty(onl?.Name))
			{
				if (!Cfg.Users.ContainsKey(onl.Name) && !Cfg.IsIgnoredUser(onl.Name))
				{
					await onl.MsgAsync("Nežinomas vartotojas", $"{onl.Name} sesija išjungiama.", ToastIcon.Info, ct: stoppingToken).ConfigureAwait(false);
					await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, Cfg.LogoutDelay)), stoppingToken).ConfigureAwait(false);
					onl.Logoff();
					return;
				}
			}
			else
			{
				LastUser = null;
				if (KillRunning)
				{
					KillStop();
				}
			}

			foreach (var i in Cfg.Users)
			{
				var login = i.Key;
				if (!sess.TryGetValue(login, out var usr))
				{
					sess[login] = usr = new Daily(i.Value.GetDay());
				}

				if (string.Equals(login, onl?.Name, StringComparison.OrdinalIgnoreCase))
				{
					if (!string.Equals(LastUser, login, StringComparison.OrdinalIgnoreCase))
					{
						LastUser = login;
						saveNow = true;
						if (usr.Ticks < 100 || usr.Locked)
						{
							await onl!.MsgAsync(
								"Prisijungimas",
								$"Laikas: {usr.Remain / 60}/{usr.Limit / 60} min. \n{usr.Start:HH:mm}-{usr.End:HH:mm} ({usr.Time})",
								ToastIcon.Unlock,
								ct: stoppingToken).ConfigureAwait(false);

							if (usr.Locked)
							{
								SessionManager.DisableUser(login);
								Disabled = login;
								await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
								onl.Lock();
								return;
							}
						}
						else
						{
							await onl!.MsgAsync($"Liko: {usr.Remain / 60} min.", "", ToastIcon.Unlock, ct: stoppingToken).ConfigureAwait(false);
						}
					}

					int maxDiff = Math.Max(Cfg.WorkerWait * 3, 60);
					int diff = Math.Clamp((int)((nowMs - _lastTickMs) / 1000L), 0, maxDiff);
					usr.Remain = Math.Max(0, usr.Remain - diff);
					usr.Ticks += diff;

					sess = await new Tick { Time = diff, User = login, Host = Host }.SendAsync(stoppingToken).ConfigureAwait(false);
					dirty = true;

					if (sess.TryGetValue(login, out usr))
					{
						if (usr.Message is not null)
						{
							await usr.Message.SendAsync(login, stoppingToken).ConfigureAwait(false);
							usr.Message = null;
						}
						if (KillRunning && !usr.Locked) KillStop();
						if (usr.Locked)
						{
							saveNow = true;
							if (!KillRunning) KillStart(onl!, stoppingToken);
						}
					}
				}
				else if (string.Equals(login, Disabled, StringComparison.OrdinalIgnoreCase) &&
					sess.TryGetValue(login, out var u) && !u.Locked)
				{
					SessionManager.DisableUser(login, false);
					Disabled = null;
				}
			}

			if (dirty && (saveNow || !Sessions.WebConn || nowMs - _lastSaveMs >= 60_000L))
			{
				sess.Save();
				_lastSaveMs = nowMs;
			}
		}
		finally
		{
			_lastTickMs = nowMs;
		}
	}

	public static void KillStart(SessionUser user, CancellationToken stoppingToken = default)
	{
		var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
		CancellationTokenSource? previous;
		lock (_killLock)
		{
			previous = _killCts;
			_killCts = cts;
		}
		if (previous is not null)
		{
			try { previous.Cancel(); }
			finally { previous.Dispose(); }
		}

		var token = cts.Token;
		_ = Task.Run(async () =>
		{
			try
			{
				int dly = Math.Max(5, Cfg.LockDelay);
				for (int i = dly; i > 10; i -= 10)
				{
					await user.MsgAsync("Laikas baigėsi", $"Sistema atsijungs po {i} sekundžių.", ToastIcon.TimeRem, true, tag: "countdown", expirationSeconds: 15, ct: token).ConfigureAwait(false);
					await Task.Delay(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
					if (await KillExtendedAsync(user.Name ?? "", token).ConfigureAwait(false))
					{
						KillStop();
						return;
					}
				}

				var sess = await Sessions.GetAsync(token).ConfigureAwait(false);
				if (!sess.TryGetValue(user.Name ?? "", out var tmp) || tmp.Locked)
				{
					user.Disable();
					Disabled = user.Name;
					await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
					user.Lock();
				}
			}
			catch (OperationCanceledException) { }
			finally
			{
				bool owned;
				lock (_killLock)
				{
					owned = ReferenceEquals(_killCts, cts);
					if (owned) _killCts = null;
				}
				if (owned)
				{
					cts.Dispose();
				}
			}
		}, CancellationToken.None);
	}

	public static void KillStop()
	{
		CancellationTokenSource? existing;
		lock (_killLock)
		{
			existing = _killCts;
			_killCts = null;
		}
		if (existing is not null)
		{
			try { existing.Cancel(); }
			finally { existing.Dispose(); }
		}
	}

	private static async Task<bool> KillExtendedAsync(string user, CancellationToken ct)
	{
		var sess = await Sessions.GetAsync(ct).ConfigureAwait(false);
		return sess.TryGetValue(user, out var tmp) && !tmp.Locked && tmp.Remain > Cfg.LockDelay;
	}
}
