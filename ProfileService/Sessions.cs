using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace ProfileService;

public class SessionUser
{
	public int Id { get; set; }
	public string? Name { get; set; }
	public bool Locked { get; set; }
	public string? Station { get; set; }
	public UserState State { get; set; }

	public void Logoff() => SessionManager.LogoffSession(Id);
	public void Lock() => SessionManager.DisconnectSession(Id);

	public void Msg(string title, string text, ToastIcon? icon = null, bool prio = false, string? tag = null, int? expirationSeconds = null) =>
		new ToastMessage(title, text) { Icon = icon, Priority = prio, Tag = tag, ExpirationSeconds = expirationSeconds }.Send(Name ?? "");

	public Task MsgAsync(string title, string text, ToastIcon? icon = null, bool prio = false, string? tag = null, int? expirationSeconds = null, CancellationToken ct = default) =>
		new ToastMessage(title, text) { Icon = icon, Priority = prio, Tag = tag, ExpirationSeconds = expirationSeconds }.SendAsync(Name ?? "", ct);

	public void Disable(bool @lock = true)
	{
		if (!string.IsNullOrWhiteSpace(Name))
		{
			SessionManager.DisableUser(Name, @lock);
		}
	}

	public enum UserState { Other, Active, Disconnected, Idle }
}

public static class SessionManager
{
	[DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
	private static extern bool WTSEnumerateSessions(IntPtr hServer, int Reserved, int Version, ref IntPtr ppSessionInfo, ref int pCount);

	[DllImport("wtsapi32.dll")]
	private static extern void WTSFreeMemory(IntPtr pMemory);

	[DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
	private static extern bool WTSQuerySessionInformation(IntPtr hServer, int SessionId, int WTSInfoClass, out IntPtr ppBuffer, out int pBytesReturned);

	[DllImport("wtsapi32.dll", SetLastError = true)]
	private static extern bool WTSLogoffSession(IntPtr hServer, int SessionId, bool bWait);

	[DllImport("wtsapi32.dll", SetLastError = true)]
	private static extern bool WTSDisconnectSession(IntPtr hServer, int SessionId, bool bWait);

	[DllImport("wtsapi32.dll", SetLastError = true)]
	private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);

	[DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool DuplicateTokenEx(IntPtr hExistingToken, uint dwDesiredAccess, IntPtr lpTokenAttributes, int impersonationLevel, int tokenType, out IntPtr phNewToken);

	[DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
	private static extern bool CreateProcessAsUser(
		IntPtr hToken,
		string? lpApplicationName,
		string? lpCommandLine,
		IntPtr lpProcessAttributes,
		IntPtr lpThreadAttributes,
		bool bInheritHandles,
		uint dwCreationFlags,
		IntPtr lpEnvironment,
		string? lpCurrentDirectory,
		ref STARTUPINFO lpStartupInfo,
		out PROCESS_INFORMATION lpProcessInformation);

	[DllImport("userenv.dll", SetLastError = true)]
	private static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, bool bInherit);

	[DllImport("userenv.dll", SetLastError = true)]
	private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool CloseHandle(IntPtr hObject);

	[DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
	private static extern int NetUserGetInfo(string? servername, string username, int level, out IntPtr bufptr);

	[DllImport("netapi32.dll")]
	private static extern int NetApiBufferFree(IntPtr buffer);

	private const uint MaximumAllowed = 0x02000000;
	private const int SecurityImpersonation = 2;
	private const int TokenPrimary = 1;
	private const uint CreateUnicodeEnvironment = 0x00000400;

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct STARTUPINFO
	{
		public int cb;
		public string? lpReserved;
		public string? lpDesktop;
		public string? lpTitle;
		public int dwX;
		public int dwY;
		public int dwXSize;
		public int dwYSize;
		public int dwXCountChars;
		public int dwYCountChars;
		public int dwFillAttribute;
		public int dwFlags;
		public short wShowWindow;
		public short cbReserved2;
		public IntPtr lpReserved2;
		public IntPtr hStdInput;
		public IntPtr hStdOutput;
		public IntPtr hStdError;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct PROCESS_INFORMATION
	{
		public IntPtr hProcess;
		public IntPtr hThread;
		public int dwProcessId;
		public int dwThreadId;
	}

	private static readonly IntPtr WtsCurrentServerHandle = IntPtr.Zero;
	private const int WtsUserName = 5;
	private const int WtsSessionInfoEx = 25;
	private const uint WtsSessionStateLock = 0x0;

	private enum WTS_CONNECT_STATE_CLASS
	{
		WTSActive, WTSConnected, WTSConnectQuery, WTSShadow,
		WTSDisconnected, WTSIdle, WTSListen, WTSReset, WTSDown, WTSInit
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct WTS_SESSION_INFO
	{
		public int SessionId;
		[MarshalAs(UnmanagedType.LPWStr)]
		public string pWinStationName;
		public WTS_CONNECT_STATE_CLASS State;
	}

	private static readonly ConcurrentDictionary<string, CancellationTokenSource> DisabledUsers = new(StringComparer.OrdinalIgnoreCase);

	public static void LogoffSession(int sessionId) =>
		_ = WTSLogoffSession(WtsCurrentServerHandle, sessionId, false);

	public static void DisconnectSession(int sessionId) =>
		_ = WTSDisconnectSession(WtsCurrentServerHandle, sessionId, false);

	public static bool LaunchProcessInSession(int sessionId, string exePath)
	{
		if (!OperatingSystem.IsWindows() || sessionId <= 0 || !File.Exists(exePath))
		{
			return false;
		}

		IntPtr userToken = IntPtr.Zero;
		IntPtr primaryToken = IntPtr.Zero;
		IntPtr envBlock = IntPtr.Zero;
		var pi = default(PROCESS_INFORMATION);

		try
		{
			if (!WTSQueryUserToken((uint)sessionId, out userToken))
			{
				return false;
			}
			if (!DuplicateTokenEx(userToken, MaximumAllowed, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out primaryToken))
			{
				return false;
			}

			_ = CreateEnvironmentBlock(out envBlock, primaryToken, false);

			var si = new STARTUPINFO
			{
				cb = Marshal.SizeOf<STARTUPINFO>(),
				lpDesktop = @"winsta0\default"
			};

			string? workDir = Path.GetDirectoryName(exePath);
			return CreateProcessAsUser(
				primaryToken,
				exePath,
				$"\"{exePath}\"",
				IntPtr.Zero,
				IntPtr.Zero,
				false,
				CreateUnicodeEnvironment,
				envBlock,
				workDir,
				ref si,
				out pi);
		}
		catch
		{
			return false;
		}
		finally
		{
			if (pi.hThread != IntPtr.Zero) _ = CloseHandle(pi.hThread);
			if (pi.hProcess != IntPtr.Zero) _ = CloseHandle(pi.hProcess);
			if (envBlock != IntPtr.Zero) _ = DestroyEnvironmentBlock(envBlock);
			if (primaryToken != IntPtr.Zero) _ = CloseHandle(primaryToken);
			if (userToken != IntPtr.Zero) _ = CloseHandle(userToken);
		}
	}

	public static bool LocalUserExists(string username)
	{
		if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(username)) { return false; }
		IntPtr buffer = IntPtr.Zero;
		try { return NetUserGetInfo(null, username, 0, out buffer) == 0; }
		catch { return false; }
		finally
		{
			if (buffer != IntPtr.Zero) { _ = NetApiBufferFree(buffer); }
		}
	}

	public static bool EnableUser(string username)
	{
		if (string.IsNullOrWhiteSpace(username) || !LocalUserExists(username)) { return false; }
		if (DisabledUsers.TryRemove(username, out var cts))
		{
			try { cts.Cancel(); }
			finally { cts.Dispose(); }
		}
		SetAccountDisabled(username, false);
		return true;
	}

	public static void DisableUser(string username, bool @lock = true)
	{
		if (string.IsNullOrWhiteSpace(username)) return;

		if (@lock)
		{
			var cts = new CancellationTokenSource();
			if (!DisabledUsers.TryAdd(username, cts))
			{
				cts.Dispose();
				return;
			}

			var token = cts.Token;
			_ = Task.Run(async () =>
			{
				try
				{
					SetAccountDisabled(username, true);
					await new ToastMessage("Vartotojas užrakintas", "")
					{
						Icon = ToastIcon.Lock,
						Priority = true
					}.SendAsync(username, token).ConfigureAwait(false);

					int delaySec = Math.Max(5, Config.Data.LockUnlock);
					await Task.Delay(TimeSpan.FromSeconds(delaySec), token).ConfigureAwait(false);
					SetAccountDisabled(username, false);
				}
				catch (OperationCanceledException) { }
				finally
				{
					if (DisabledUsers.TryRemove(new KeyValuePair<string, CancellationTokenSource>(username, cts)))
					{
						cts.Dispose();
					}
				}
			}, CancellationToken.None);
		}
		else if (DisabledUsers.TryRemove(username, out var existing))
		{
			try { existing.Cancel(); }
			finally { existing.Dispose(); }
			SetAccountDisabled(username, false);
		}
	}

	public static void CancelAll()
	{
		foreach (var kv in DisabledUsers.ToArray())
		{
			if (DisabledUsers.TryRemove(kv))
			{
				try { kv.Value.Cancel(); }
				finally { kv.Value.Dispose(); }
			}
		}
	}

	private static void SetAccountDisabled(string user, bool disabled)
	{
		var psi = new ProcessStartInfo("net")
		{
			CreateNoWindow = true,
			UseShellExecute = false
		};
		psi.ArgumentList.Add("user");
		psi.ArgumentList.Add(user);
		psi.ArgumentList.Add(disabled ? "/active:no" : "/active:yes");
		Process.Start(psi)?.Dispose();
	}

	private static SessionUser.UserState MapState(WTS_CONNECT_STATE_CLASS state) => state switch
	{
		WTS_CONNECT_STATE_CLASS.WTSActive => SessionUser.UserState.Active,
		WTS_CONNECT_STATE_CLASS.WTSDisconnected => SessionUser.UserState.Disconnected,
		WTS_CONNECT_STATE_CLASS.WTSIdle => SessionUser.UserState.Idle,
		_ => SessionUser.UserState.Other
	};

	public static SessionUser? GetActive() => GetAll(true).FirstOrDefault();

	public static List<SessionUser> GetAll(bool unlocked = false)
	{
		var ret = new List<SessionUser>();
		IntPtr ppSessionInfo = IntPtr.Zero;
		int count = 0;

		if (!WTSEnumerateSessions(WtsCurrentServerHandle, 0, 1, ref ppSessionInfo, ref count))
		{
			return ret;
		}

		try
		{
			int dataSize = Marshal.SizeOf<WTS_SESSION_INFO>();
			IntPtr current = ppSessionInfo;
			for (int i = 0; i < count; i++)
			{
				var si = Marshal.PtrToStructure<WTS_SESSION_INFO>(current);
				current = IntPtr.Add(current, dataSize);

				if (unlocked && si.State != WTS_CONNECT_STATE_CLASS.WTSActive)
				{
					continue;
				}

				bool locked = IsSessionLocked(si.SessionId);
				if (unlocked && locked)
				{
					continue;
				}

				if (WTSQuerySessionInformation(WtsCurrentServerHandle, si.SessionId, WtsUserName, out IntPtr buffer, out int bytes))
				{
					try
					{
						if (bytes > 2)
						{
							string username = Marshal.PtrToStringUni(buffer) ?? string.Empty;
							if (!string.IsNullOrEmpty(username))
							{
								ret.Add(new SessionUser
								{
									Id = si.SessionId,
									Name = username.ToLowerInvariant(),
									State = MapState(si.State),
									Station = si.pWinStationName,
									Locked = locked
								});
							}
						}
					}
					finally
					{
						WTSFreeMemory(buffer);
					}
				}
			}
		}
		finally
		{
			if (ppSessionInfo != IntPtr.Zero)
			{
				WTSFreeMemory(ppSessionInfo);
			}
		}

		return ret;
	}

	[StructLayout(LayoutKind.Sequential)] private struct WTSINFOEX { public uint Level; public uint Reserved; public WTSINFOEX_LEVEL Data; }
	[StructLayout(LayoutKind.Sequential)] private struct WTSINFOEX_LEVEL { public WTSINFOEX_LEVEL1 WTSInfoExLevel1; }
	[StructLayout(LayoutKind.Sequential)] private struct WTSINFOEX_LEVEL1 { public uint SessionId; public uint SessionState; public int SessionFlags; }

	private static bool IsSessionLocked(int sessionId)
	{
		if (WTSQuerySessionInformation(WtsCurrentServerHandle, sessionId, WtsSessionInfoEx, out IntPtr buffer, out int bytes))
		{
			try
			{
				if (bytes >= Marshal.SizeOf<WTSINFOEX>())
				{
					var info = Marshal.PtrToStructure<WTSINFOEX>(buffer);
					if (info.Level == 1)
					{
						return info.Data.WTSInfoExLevel1.SessionFlags == WtsSessionStateLock;
					}
				}
			}
			finally
			{
				WTSFreeMemory(buffer);
			}
		}
		return false;
	}

	public static void Send(this ToastMessage msg, string username) =>
		SendAsync(msg, username).GetAwaiter().GetResult();

	public static async Task SendAsync(this ToastMessage msg, string username, CancellationToken ct = default)
	{
		if (string.IsNullOrWhiteSpace(username)) return;
		try
		{
			using var client = new NamedPipeClientStream(".", ToastPipe.GetPipeName(username), PipeDirection.Out, PipeOptions.Asynchronous);
			await client.ConnectAsync(1000, ct).ConfigureAwait(false);
			await JsonSerializer.SerializeAsync(client, msg, ToastJsonContext.Default.ToastMessage, ct).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
		catch { }
	}
}
