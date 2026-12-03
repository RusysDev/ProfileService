using ProfileService;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace ProfileServer;

public static class Sessions {
	private static readonly object _lock = new();
	private static readonly Dictionary<string, SessionUsers> _data = new(StringComparer.Ordinal);
	private static readonly HashSet<string> _dirtyDates = new(StringComparer.Ordinal);
	private static readonly string _logDir = Path.Combine(AppContext.BaseDirectory, "log");
	private static long _version = 1;

	public static string FormatETag(DateTime now, long version) =>
		$"\"s-{now.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture)}-{version}\"";

	public static SessionUsers Get() => GetSnapshot(out _);

	public static SessionUsers? GetIfModified(Func<string, bool> isNotModified, out string etag) {
		string? savePath = null;
		string? saveJson = null;
		SessionUsers? snapshot = null;
		DateTime now = DateTime.Now;

		lock (_lock) {
			var sess = GetOrLoadTodayLocked(now, out bool changed);
			if (changed) {
				_version++;
				savePath = GetLogPath(sess.Date);
				saveJson = JsonSerializer.Serialize(sess, SharedFileJsonContext.Default.SessionUsers);
				_dirtyDates.Remove(sess.Date);
			}
			etag = FormatETag(now, _version);
			if (!isNotModified(etag)) {
				snapshot = sess.Clone();
			}
		}

		if (savePath is not null && saveJson is not null) {
			FileStorage.AtomicWriteAllText(savePath, saveJson);
		}

		return snapshot;
	}

	public static SessionUsers GetSnapshot(out long version) {
		string? savePath = null;
		string? saveJson = null;
		SessionUsers snapshot;
		DateTime now = DateTime.Now;

		lock (_lock) {
			var sess = GetOrLoadTodayLocked(now, out bool changed);
			if (changed) {
				_version++;
				savePath = GetLogPath(sess.Date);
				saveJson = JsonSerializer.Serialize(sess, SharedFileJsonContext.Default.SessionUsers);
				_dirtyDates.Remove(sess.Date);
			}
			version = _version;
			snapshot = sess.Clone();
		}

		if (savePath is not null && saveJson is not null) {
			FileStorage.AtomicWriteAllText(savePath, saveJson);
		}

		return snapshot;
	}

	public static SessionUsers Tick(Tick tick, out string etag) {
		DateTime now = DateTime.Now;
		lock (_lock) {
			var sess = GetOrLoadTodayLocked(now, out bool changed);
			int maxTick = Math.Max(Config.GetWorkerWait() * 3, 60);
			int clampedTime = Math.Clamp(tick.Time, 0, maxTick);

			if (!string.IsNullOrWhiteSpace(tick.User) && sess.TryGetValue(tick.User, out var dt)) {
				dt.Ticks += clampedTime;
				dt.Remain = Math.Max(0, dt.Remain - clampedTime);

				// Snapshot BEFORE clearing Message/Incr so the ticking client reliably receives pending messages
				var response = sess.Clone();

				dt.Incr = null;
				dt.Message = null;
				_dirtyDates.Add(sess.Date);
				_version++;
				etag = FormatETag(now, _version);
				return response;
			}

			if (changed) {
				_dirtyDates.Add(sess.Date);
				_version++;
			}
			etag = FormatETag(now, _version);
			return sess.Clone();
		}
	}

	public static SessionUsers? SetLimit(string user, Day limits) {
		string? savePath = null;
		string? saveJson = null;
		SessionUsers? snapshot = null;

		lock (_lock) {
			var sess = GetOrLoadTodayLocked(DateTime.Now, out _);
			if (sess.TryGetValue(user, out var dt)) {
				dt.SetLimit(limits);
				_version++;
				snapshot = sess.Clone();
				savePath = GetLogPath(sess.Date);
				saveJson = JsonSerializer.Serialize(sess, SharedFileJsonContext.Default.SessionUsers);
				_dirtyDates.Remove(sess.Date);
			}
		}

		if (savePath is not null && saveJson is not null) {
			FileStorage.AtomicWriteAllText(savePath, saveJson);
		}

		return snapshot;
	}

	public static SessionUsers? SetMessage(string user, ToastMessage msg) {
		string? savePath = null;
		string? saveJson = null;
		SessionUsers? snapshot = null;

		lock (_lock) {
			var sess = GetOrLoadTodayLocked(DateTime.Now, out _);
			if (sess.TryGetValue(user, out var dt)) {
				dt.Message = msg;
				_version++;
				snapshot = sess.Clone();
				savePath = GetLogPath(sess.Date);
				saveJson = JsonSerializer.Serialize(sess, SharedFileJsonContext.Default.SessionUsers);
				_dirtyDates.Remove(sess.Date);
			}
		}

		if (savePath is not null && saveJson is not null) {
			FileStorage.AtomicWriteAllText(savePath, saveJson);
		}

		return snapshot;
	}

	public static void FlushDirty() {
		List<(string Path, string Json)>? toWrite = null;

		lock (_lock) {
			if (_dirtyDates.Count > 0) {
				toWrite = new List<(string, string)>(_dirtyDates.Count);
				foreach (var date in _dirtyDates) {
					if (_data.TryGetValue(date, out var sess)) {
						toWrite.Add((GetLogPath(date), JsonSerializer.Serialize(sess, SharedFileJsonContext.Default.SessionUsers)));
					}
				}
				_dirtyDates.Clear();
			}

			// Evict cached sessions from previous days after queuing them for flush
			string today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
			if (_data.Count > 1) {
				List<string>? staleKeys = null;
				foreach (var key in _data.Keys) {
					if (!string.Equals(key, today, StringComparison.Ordinal)) {
						(staleKeys ??= []).Add(key);
					}
				}
				if (staleKeys is not null) {
					foreach (var key in staleKeys) {
						_data.Remove(key);
					}
				}
			}
		}

		if (toWrite is not null) {
			foreach (var (path, json) in toWrite) {
				FileStorage.AtomicWriteAllText(path, json);
			}
		}
	}

	private static SessionUsers GetOrLoadTodayLocked(DateTime now, out bool changed) {
		string date = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
		changed = false;

		if (!_data.TryGetValue(date, out var sess)) {
			sess = SessionUsers.LoadFromFile(GetLogPath(date), date);
			_data[date] = sess;
			changed = true;
		}

		foreach (var kv in Config.GetUsersSnapshot()) {
			if (!sess.ContainsKey(kv.Key)) {
				sess[kv.Key] = new Daily(kv.Value.GetDay(now.DayOfWeek));
				changed = true;
			}
		}

		return sess;
	}

	private static string GetLogPath(string date) => Path.Combine(_logDir, $"{date}.json");
}

public sealed partial class SessionFlushService(ILogger<SessionFlushService> logger) : BackgroundService {
	private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(30);

	[LoggerMessage(Level = LogLevel.Error, Message = "Failed to flush session logs to disk.")]
	private static partial void LogFlushError(ILogger logger, Exception ex);

	protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
		using var timer = new PeriodicTimer(FlushInterval);
		try {
			while (await timer.WaitForNextTickAsync(stoppingToken)) {
				TryFlush();
			}
		}
		catch (OperationCanceledException) { }
		finally {
			TryFlush();
		}
	}

	private void TryFlush() {
		try {
			Sessions.FlushDirty();
		}
		catch (Exception ex) {
			LogFlushError(logger, ex);
		}
	}
}

public static class Config {
	private static readonly object _lock = new();
	private static readonly string _cfgPath = Path.Combine(AppContext.BaseDirectory, "config.json");
	private static long _version = 1;

	public static ServerConfig Data { get; private set; }

	public static long Version {
		get { lock (_lock) return _version; }
	}

	static Config() {
		Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "log"));
		ServerConfig? loaded = null;
		if (File.Exists(_cfgPath)) {
			loaded = JsonSerializer.Deserialize(File.ReadAllText(_cfgPath), SharedFileJsonContext.Default.ServerConfig);
		}
		Data = loaded ?? new ServerConfig();
		if (string.IsNullOrWhiteSpace(Data.Client.ServerSecret)) {
			Data.Client.ServerSecret = GenerateSecret();
		}
		Data.Client.Users = new Dictionary<string, UserConfig>(Data.Client.Users, StringComparer.OrdinalIgnoreCase);
		Save();
	}

	private static string GenerateSecret() {
		const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
		return RandomNumberGenerator.GetString(chars, 32);
	}

	public static int GetWorkerWait() {
		lock (_lock) {
			return Data.Client.WorkerWait;
		}
	}

	public static ClientConfig GetClientSnapshot(out long version) {
		lock (_lock) {
			version = _version;
			return Data.Client;
		}
	}

	public static Dictionary<string, UserConfig> GetUsersSnapshot() {
		lock (_lock) {
			return Data.Client.Users;
		}
	}

	public static void SetBuildVersions(string serviceVersion, string toastVersion, string clientBuildCode) {
		lock (_lock) {
			bool changed = false;
			if (!string.IsNullOrEmpty(serviceVersion) && Data.Client.ServiceVersion != serviceVersion) {
				Data.Client.ServiceVersion = serviceVersion;
				changed = true;
			}
			if (!string.IsNullOrEmpty(toastVersion) && Data.Client.ToastVersion != toastVersion) {
				Data.Client.ToastVersion = toastVersion;
				changed = true;
			}
			if (!string.IsNullOrEmpty(clientBuildCode) && Data.Client.ClientBuildCode != clientBuildCode) {
				Data.Client.ClientBuildCode = clientBuildCode;
				changed = true;
			}
			if (changed) {
				_version++;
			}
		}
	}

	public static (string UserName, string UserPass) GetAdminCredentials() {
		lock (_lock) {
			return (Data.UserName, Data.UserPass);
		}
	}

	public static string GetServerSecret() {
		lock (_lock) {
			return Data.Client.ServerSecret;
		}
	}

	public static void UpdateUsers(Dictionary<string, UserConfig> users) {
		string json;
		lock (_lock) {
			var updated = new Dictionary<string, UserConfig>(Data.Client.Users, StringComparer.OrdinalIgnoreCase);
			foreach (var kv in users) {
				updated[kv.Key] = kv.Value;
			}
			Data.Client.Users = updated;
			_version++;
			json = JsonSerializer.Serialize(Data, SharedFileJsonContext.Default.ServerConfig);
		}
		FileStorage.AtomicWriteAllText(_cfgPath, json);
	}

	public static void Save() {
		string json;
		lock (_lock) {
			json = JsonSerializer.Serialize(Data, SharedFileJsonContext.Default.ServerConfig);
		}
		FileStorage.AtomicWriteAllText(_cfgPath, json);
	}
}
