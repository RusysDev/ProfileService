using Microsoft.Extensions.Hosting.WindowsServices;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text.Json;

namespace ProfileService;

internal static partial class SelfUpdater {
	private static readonly SemaphoreSlim _gate = new(1, 1);
	private static readonly object _stateLock = new();
	private static readonly string UpdatesDir = Path.Combine(AppContext.BaseDirectory, "updates");
	private static readonly string StagingDir = Path.Combine(UpdatesDir, "staging");
	private static readonly string FailedHashesPath = Path.Combine(UpdatesDir, "failed.txt");

	private static EntityTagHeaderValue? _lastManifestETag;
	private static HashSet<string>? _failedHashes;

	[LoggerMessage(Level = LogLevel.Information, Message = "Updating Toast to {Version} ({BuildCode}) -> {TargetPath}")]
	private static partial void LogToastUpdating(ILogger logger, string version, string buildCode, string targetPath);

	[LoggerMessage(Level = LogLevel.Information, Message = "Toast updated successfully to {Version}.")]
	private static partial void LogToastUpdated(ILogger logger, string version);

	[LoggerMessage(Level = LogLevel.Information, Message = "Staging ProfileService update {Version} ({BuildCode}) -> {TargetPath}")]
	private static partial void LogServiceStaging(ILogger logger, string version, string buildCode, string targetPath);

	[LoggerMessage(Level = LogLevel.Information, Message = "ProfileService {Version} passed --verify ({Output}). Launching verified swap helper...")]
	private static partial void LogServiceVerified(ILogger logger, string version, string output);

	[LoggerMessage(Level = LogLevel.Warning, Message = "Update warning: {Details}")]
	private static partial void LogWarn(ILogger logger, string details);

	[LoggerMessage(Level = LogLevel.Error, Message = "Update error: {Details}")]
	private static partial void LogErr(ILogger logger, string details, Exception? ex = null);

	public static async Task CheckAndApplyAsync(ILogger logger, CancellationToken ct) {
		if (!Config.Data.AutoUpdate || ProfileWorkerService.KillRunning) {
			return;
		}
		if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false)) {
			return;
		}

		try {
			CleanupStaging();

			var manifest = await FetchManifestAsync(ct).ConfigureAwait(false);
			if (manifest is null) {
				return;
			}

			// 1. Update Toast first (non-disruptive)
			var toastArtifact = FindArtifact(manifest, "toast");
			if (toastArtifact is not null) {
				await TryUpdateToastAsync(toastArtifact, logger, ct).ConfigureAwait(false);
			}

			// 2. Self-update ProfileService (only when running as an installed Windows Service)
			if (OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService()) {
				var serviceArtifact = FindArtifact(manifest, "service");
				if (serviceArtifact is not null) {
					await TryUpdateServiceAsync(serviceArtifact, logger, ct).ConfigureAwait(false);
				}
			}
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
		catch (Exception ex) {
			LogErr(logger, "Unhandled exception during update check", ex);
		}
		finally {
			_gate.Release();
		}
	}

	private static async Task<BuildManifest?> FetchManifestAsync(CancellationToken ct) {
		using var req = new HttpRequestMessage(HttpMethod.Get, "/api/version");
		EntityTagHeaderValue? etag;
		lock (_stateLock) etag = _lastManifestETag;
		if (etag is not null) {
			req.Headers.IfNoneMatch.Add(etag);
		}

		using var rsp = await Config.HClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
		if (rsp.StatusCode is HttpStatusCode.NotModified or HttpStatusCode.NotFound) {
			return null;
		}
		if (!rsp.IsSuccessStatusCode) {
			return null;
		}

		string json = await rsp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
		var manifest = JsonSerializer.Deserialize(json, SharedApiJsonContext.Default.BuildManifest);
		if (manifest is not null && rsp.Headers.ETag is not null) {
			lock (_stateLock) _lastManifestETag = rsp.Headers.ETag;
		}
		return manifest;
	}

	private static BuildArtifactFile? FindArtifact(BuildManifest manifest, string id) {
		foreach (var file in manifest.Files) {
			if (string.Equals(file.Id, id, StringComparison.OrdinalIgnoreCase)) {
				return file;
			}
		}
		return null;
	}

	private static async Task TryUpdateToastAsync(BuildArtifactFile artifact, ILogger logger, CancellationToken ct) {
		if (string.IsNullOrWhiteSpace(artifact.Sha256) || IsFailedHash(artifact.Sha256)) {
			return;
		}

		string targetPath = string.IsNullOrWhiteSpace(Config.Data.ToastPath)
			? Path.Combine(AppContext.BaseDirectory, "LaikoLimitas.exe")
			: Config.Data.ToastPath.Trim();

		string? currentSha = File.Exists(targetPath) ? ComputeFileSha256(targetPath) : null;
		if (string.Equals(currentSha, artifact.Sha256, StringComparison.OrdinalIgnoreCase)) {
			return;
		}

		LogToastUpdating(logger, artifact.Version, artifact.BuildCode, targetPath);
		string stagedPath = Path.Combine(StagingDir, $"toast-{artifact.BuildCode}.exe");

		if (!await DownloadAndVerifyArtifactAsync("/api/download/toast", stagedPath, artifact, logger, ct).ConfigureAwait(false)) {
			return;
		}

		if (OperatingSystem.IsWindows()) {
			var (ok, output) = await RunVerifyProcessAsync(stagedPath, ["--verify"], TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
			if (!ok) {
				LogWarn(logger, $"Toast pre-swap verification failed for {artifact.Version}: {output}");
				RecordFailedHash(artifact.Sha256);
				TryDelete(stagedPath);
				return;
			}

			try {
				StopToastProcesses(targetPath);

				string? targetDir = Path.GetDirectoryName(targetPath);
				if (!string.IsNullOrEmpty(targetDir)) {
					Directory.CreateDirectory(targetDir);
				}

				if (File.Exists(targetPath)) {
					File.Copy(targetPath, targetPath + ".bak", overwrite: true);
				}

				ReplaceFileWithRetry(stagedPath, targetPath);
				UpdateToastAutoStartRegistry(targetPath);

				// Relaunch Toast into any active interactive user sessions
				foreach (var session in SessionManager.GetAll(unlocked: false)) {
					if (session.State == SessionUser.UserState.Active && session.Id > 0) {
						_ = SessionManager.LaunchProcessInSession(session.Id, targetPath);
					}
				}

				LogToastUpdated(logger, artifact.Version);
			}
			catch (Exception ex) {
				LogErr(logger, $"Failed replacing Toast at '{targetPath}'", ex);
				string backup = targetPath + ".bak";
				if (!File.Exists(targetPath) && File.Exists(backup)) {
					try { File.Copy(backup, targetPath, overwrite: true); } catch { }
				}
			}
			finally {
				TryDelete(stagedPath);
			}
		}
		else {
			TryDelete(stagedPath);
		}
	}

	[SupportedOSPlatform("windows")]
	private static async Task TryUpdateServiceAsync(BuildArtifactFile artifact, ILogger logger, CancellationToken ct) {
		if (string.IsNullOrWhiteSpace(artifact.Sha256) || IsFailedHash(artifact.Sha256)) {
			return;
		}

		string? currentExe = Environment.ProcessPath;
		if (string.IsNullOrEmpty(currentExe) || !File.Exists(currentExe)) {
			return;
		}

		string targetExe = string.IsNullOrWhiteSpace(Config.Data.ServicePath)
			? currentExe
			: Config.Data.ServicePath.Trim();

		string currentSha = ComputeFileSha256(currentExe);
		bool sameBinary = string.Equals(currentSha, artifact.Sha256, StringComparison.OrdinalIgnoreCase);
		bool sameLocation = string.Equals(Path.GetFullPath(currentExe), Path.GetFullPath(targetExe), StringComparison.OrdinalIgnoreCase);
		if (sameBinary && sameLocation) {
			return;
		}

		LogServiceStaging(logger, artifact.Version, artifact.BuildCode, targetExe);
		string stagedPath = Path.Combine(StagingDir, $"service-{artifact.BuildCode}.exe");

		if (!await DownloadAndVerifyArtifactAsync("/api/download/service", stagedPath, artifact, logger, ct).ConfigureAwait(false)) {
			return;
		}

		// Pre-swap verification: execute the new binary's --verify self-check against real config & server
		var (verified, verifyOut) = await RunVerifyProcessAsync(
			stagedPath,
			["--verify", "--config", Config.CfgFile],
			TimeSpan.FromSeconds(20),
			ct).ConfigureAwait(false);

		if (!verified) {
			LogWarn(logger, $"ProfileService pre-swap verification FAILED for {artifact.Version}; keeping current service. Output: {verifyOut}");
			RecordFailedHash(artifact.Sha256);
			TryDelete(stagedPath);
			return;
		}

		LogServiceVerified(logger, artifact.Version, verifyOut);

		string serviceName = string.IsNullOrWhiteSpace(Config.Data.ServiceName) ? "WinProfService" : Config.Data.ServiceName.Trim();
		string displayName = string.IsNullOrWhiteSpace(Config.Data.ServiceDisplayName) ? "Windows Profile Service" : Config.Data.ServiceDisplayName.Trim();

		var psi = new ProcessStartInfo(stagedPath) {
			CreateNoWindow = true,
			UseShellExecute = false,
			WorkingDirectory = StagingDir
		};
		psi.ArgumentList.Add("--apply-update");
		psi.ArgumentList.Add("--service");
		psi.ArgumentList.Add(serviceName);
		psi.ArgumentList.Add("--display");
		psi.ArgumentList.Add(displayName);
		psi.ArgumentList.Add("--target");
		psi.ArgumentList.Add(targetExe);
		psi.ArgumentList.Add("--current");
		psi.ArgumentList.Add(currentExe);
		psi.ArgumentList.Add("--sha");
		psi.ArgumentList.Add(artifact.Sha256);
		psi.ArgumentList.Add("--parent-pid");
		psi.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
		psi.ArgumentList.Add("--failed-file");
		psi.ArgumentList.Add(FailedHashesPath);

		Process.Start(psi)?.Dispose();
	}

	private static async Task<bool> DownloadAndVerifyArtifactAsync(
		string endpoint,
		string stagedPath,
		BuildArtifactFile artifact,
		ILogger logger,
		CancellationToken ct) {
		Directory.CreateDirectory(StagingDir);
		string partPath = stagedPath + ".part";
		TryDelete(partPath);
		TryDelete(stagedPath);

		try {
			using var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) };
			using var downloadClient = new HttpClient(handler) {
				BaseAddress = new Uri(Config.Data.ServerHost),
				Timeout = TimeSpan.FromMinutes(2)
			};
			if (!string.IsNullOrEmpty(Config.Data.ServerSecret)) {
				downloadClient.DefaultRequestHeaders.Add("X-API-Key", Config.Data.ServerSecret);
			}

			using var rsp = await downloadClient.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
			if (!rsp.IsSuccessStatusCode) {
				LogWarn(logger, $"Download '{endpoint}' returned HTTP {(int)rsp.StatusCode}.");
				return false;
			}

			await using (var remote = await rsp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
			await using (var local = File.Create(partPath)) {
				await remote.CopyToAsync(local, ct).ConfigureAwait(false);
			}

			long actualSize = new FileInfo(partPath).Length;
			if (artifact.Size > 0 && actualSize != artifact.Size) {
				LogWarn(logger, $"Downloaded size mismatch for '{endpoint}': expected {artifact.Size}, got {actualSize}.");
				TryDelete(partPath);
				return false;
			}

			string actualSha = ComputeFileSha256(partPath);
			if (!string.Equals(actualSha, artifact.Sha256, StringComparison.OrdinalIgnoreCase)) {
				LogWarn(logger, $"SHA-256 mismatch for '{endpoint}': expected {artifact.Sha256}, got {actualSha}.");
				TryDelete(partPath);
				return false;
			}

			File.Move(partPath, stagedPath, overwrite: true);
			return true;
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested) {
			TryDelete(partPath);
			throw;
		}
		catch (Exception ex) {
			LogErr(logger, $"Failed downloading '{endpoint}'", ex);
			TryDelete(partPath);
			return false;
		}
	}

	private static async Task<(bool Ok, string Output)> RunVerifyProcessAsync(
		string exePath,
		string[] arguments,
		TimeSpan timeout,
		CancellationToken ct) {
		var psi = new ProcessStartInfo(exePath) {
			CreateNoWindow = true,
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory
		};
		foreach (var arg in arguments) {
			psi.ArgumentList.Add(arg);
		}

		using var proc = Process.Start(psi);
		if (proc is null) {
			return (false, "Failed to start verification process.");
		}

		using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
		timeoutCts.CancelAfter(timeout);

		var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
		var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

		try {
			await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
			try { proc.Kill(entireProcessTree: true); } catch { }
			return (false, $"Verification timed out after {timeout.TotalSeconds:0}s.");
		}

		string stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
		string stderr = (await stderrTask.ConfigureAwait(false)).Trim();

		bool ok = proc.ExitCode == 0 && stdout.Contains("VERIFY_OK:", StringComparison.Ordinal);
		string combined = string.IsNullOrEmpty(stderr) ? stdout : $"{stdout} | stderr: {stderr}";
		return (ok, combined);
	}

	/// <summary>
	/// Executed by the newly downloaded ProfileService binary via `--verify [--config path]`.
	/// Verifies runtime loading, JSON contexts, config schema, WTS P/Invoke, DI host construction,
	/// and live authenticated server connectivity before any service replacement occurs.
	/// </summary>
	public static async Task<int> RunSelfVerifyAsync(string[] args) {
		try {
			string? configPath = GetArgValue(args, "--config");
			bool skipNetwork = args.Any(a => a.Equals("--skip-network", StringComparison.OrdinalIgnoreCase));

			// 1. Verify JSON source contexts round-trip cleanly
			var testTick = new Tick { Host = Environment.MachineName, User = "verify", Time = 5 };
			string tickJson = JsonSerializer.Serialize(testTick, SharedApiJsonContext.Default.Tick);
			if (JsonSerializer.Deserialize(tickJson, SharedApiJsonContext.Default.Tick)?.User != "verify") {
				Console.Error.WriteLine("Tick JSON source-gen self-check failed.");
				return 1;
			}

			// 2. Verify config file deserialization if provided
			ClientConfig? cfg = null;
			if (!string.IsNullOrWhiteSpace(configPath)) {
				if (!File.Exists(configPath)) {
					Console.Error.WriteLine($"Config file not found: {configPath}");
					return 1;
				}
				cfg = JsonSerializer.Deserialize(File.ReadAllText(configPath), SharedFileJsonContext.Default.ClientConfig);
				if (cfg is null) {
					Console.Error.WriteLine("Config deserialized to null.");
					return 1;
				}
			}

			// 3. Verify WTS Win32 P/Invoke works on Windows
			if (OperatingSystem.IsWindows()) {
				_ = SessionManager.GetAll();
			}

			// 4. Verify DI container & Windows Service host build without throwing
			Environment.SetEnvironmentVariable("DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE", "false");
			var builder = Host.CreateApplicationBuilder();
			builder.Logging.ClearProviders();
			builder.Services.AddWindowsService();
			builder.Services.AddHostedService<ProfileWorkerService>();
			using (var testHost = builder.Build()) {
				_ = testHost.Services.GetServices<IHostedService>().ToList();
			}

			// 5. Verify live authenticated connectivity & API deserialization against ProfileServer
			string? secret = SecretStore.TryGet();
			if (string.IsNullOrWhiteSpace(secret)) {
				secret = cfg?.ServerSecret;
			}
			if (!skipNetwork && cfg is not null && !string.IsNullOrWhiteSpace(cfg.ServerHost) && !string.IsNullOrWhiteSpace(secret)) {
				using var client = new HttpClient {
					BaseAddress = new Uri(cfg.ServerHost),
					Timeout = TimeSpan.FromSeconds(5)
				};
				client.DefaultRequestHeaders.Add("X-API-Key", secret);
				using var rsp = await client.GetAsync("/api/config").ConfigureAwait(false);
				if (!rsp.IsSuccessStatusCode) {
					Console.Error.WriteLine($"Server /api/config verification returned HTTP {(int)rsp.StatusCode}.");
					return 1;
				}
				string body = await rsp.Content.ReadAsStringAsync().ConfigureAwait(false);
				var remoteCfg = JsonSerializer.Deserialize(body, SharedApiJsonContext.Default.ClientConfig);
				if (remoteCfg is null) {
					Console.Error.WriteLine("Server /api/config deserialized to null.");
					return 1;
				}
			}

			string version = Assembly.GetExecutingAssembly()
				.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "v1";
			Console.WriteLine($"VERIFY_OK:{version}");
			return 0;
		}
		catch (Exception ex) {
			Console.Error.WriteLine($"Self-verify failed: {ex.GetType().Name}: {ex.Message}");
			return 1;
		}
	}

	/// <summary>
	/// Executed by the verified staged binary via `--apply-update ...` to stop the Windows Service,
	/// back up and atomically replace the executable, start the updated service, verify 5 s stability,
	/// and automatically roll back to `.bak` on failure.
	/// </summary>
	public static int RunApplyUpdate(string[] args) {
		if (!OperatingSystem.IsWindows()) {
			Console.Error.WriteLine("--apply-update is only supported on Windows.");
			return 1;
		}
		return RunApplyUpdateWindows(args);
	}

	[SupportedOSPlatform("windows")]
	private static int RunApplyUpdateWindows(string[] args) {
		string serviceName = GetArgValue(args, "--service") ?? "WinProfService";
		string displayName = GetArgValue(args, "--display") ?? "Windows Profile Service";
		string targetExe = GetArgValue(args, "--target") ?? "";
		string currentExe = GetArgValue(args, "--current") ?? targetExe;
		string sha = GetArgValue(args, "--sha") ?? "";
		string failedFile = GetArgValue(args, "--failed-file") ?? FailedHashesPath;
		int parentPid = int.TryParse(GetArgValue(args, "--parent-pid"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) ? pid : 0;

		string? stagedExe = Environment.ProcessPath;
		if (string.IsNullOrWhiteSpace(stagedExe) || string.IsNullOrWhiteSpace(targetExe)) {
			return 1;
		}

		string targetDir = Path.GetDirectoryName(targetExe) ?? AppContext.BaseDirectory;
		string logPath = Path.Combine(targetDir, "log", "updater.log");
		string backupPath = targetExe + ".bak";
		bool pathChanged = !string.Equals(Path.GetFullPath(currentExe), Path.GetFullPath(targetExe), StringComparison.OrdinalIgnoreCase);

		WriteUpdaterLog(logPath, $"Starting apply-update for '{serviceName}': '{stagedExe}' -> '{targetExe}' (sha={sha})");

		try {
			using var sc = new ServiceController(serviceName);
			StopServiceAndWait(sc, parentPid, logPath);

			Directory.CreateDirectory(targetDir);

			// If ServicePath moved to a new folder, migrate config.json so the new service connects immediately
			if (pathChanged) {
				string oldCfg = Path.Combine(Path.GetDirectoryName(currentExe) ?? "", "config.json");
				string newCfg = Path.Combine(targetDir, "config.json");
				if (File.Exists(oldCfg) && !File.Exists(newCfg)) {
					File.Copy(oldCfg, newCfg, overwrite: false);
				}
			}

			string backupSource = File.Exists(targetExe) ? targetExe : currentExe;
			if (File.Exists(backupSource)) {
				File.Copy(backupSource, backupPath, overwrite: true);
			}

			ReplaceFileWithRetry(stagedExe, targetExe);

			if (pathChanged) {
				ConfigureServiceBinPath(serviceName, targetExe, displayName);
			}

			sc.Refresh();
			sc.Start();
			sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));

			// Post-start stability window: confirm the newly started service stays alive
			Thread.Sleep(TimeSpan.FromSeconds(5));
			sc.Refresh();
			if (sc.Status != ServiceControllerStatus.Running) {
				throw new InvalidOperationException($"Service entered state '{sc.Status}' during post-start stability check.");
			}

			WriteUpdaterLog(logPath, $"Update applied and verified running for '{serviceName}' (sha={sha}).");
			return 0;
		}
		catch (Exception ex) {
			WriteUpdaterLog(logPath, $"Update FAILED ({ex.GetType().Name}: {ex.Message}). Initiating automatic rollback...");
			RecordFailedHashToFile(failedFile, sha);

			try {
				using var sc = new ServiceController(serviceName);
				StopServiceAndWait(sc, 0, logPath);

				if (File.Exists(backupPath)) {
					ReplaceFileWithRetry(backupPath, targetExe);
				}
				if (pathChanged && File.Exists(currentExe)) {
					ConfigureServiceBinPath(serviceName, currentExe, displayName);
				}

				sc.Refresh();
				sc.Start();
				sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
				WriteUpdaterLog(logPath, $"Rollback succeeded; previous '{serviceName}' is running.");
			}
			catch (Exception rollbackEx) {
				WriteUpdaterLog(logPath, $"CRITICAL: Rollback failed: {rollbackEx.GetType().Name}: {rollbackEx.Message}");
			}

			return 1;
		}
	}

	[SupportedOSPlatform("windows")]
	private static void StopServiceAndWait(ServiceController sc, int parentPid, string logPath) {
		try {
			sc.Refresh();
			if (sc.Status != ServiceControllerStatus.Stopped && sc.Status != ServiceControllerStatus.StopPending) {
				sc.Stop();
			}
			sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
		}
		catch (Exception ex) {
			WriteUpdaterLog(logPath, $"StopService notice: {ex.Message}");
		}

		if (parentPid > 0) {
			try {
				using var parent = Process.GetProcessById(parentPid);
				parent.WaitForExit(10_000);
			}
			catch { }
		}
	}

	private static void ConfigureServiceBinPath(string serviceName, string binPath, string displayName) {
		var psi = new ProcessStartInfo("sc.exe") {
			CreateNoWindow = true,
			UseShellExecute = false
		};
		psi.ArgumentList.Add("config");
		psi.ArgumentList.Add(serviceName);
		psi.ArgumentList.Add("binPath=");
		psi.ArgumentList.Add($"\"{binPath}\"");
		psi.ArgumentList.Add("displayname=");
		psi.ArgumentList.Add(displayName);
		using var proc = Process.Start(psi);
		proc?.WaitForExit(10_000);
	}

	private static void StopToastProcesses(string targetPath) {
		var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { targetPath };
		string? regPath = ReadToastAutoStartRegistry();
		if (!string.IsNullOrWhiteSpace(regPath)) {
			paths.Add(regPath);
		}

		foreach (var proc in Process.GetProcesses()) {
			try {
				string? procPath = proc.MainModule?.FileName;
				if (!string.IsNullOrEmpty(procPath) && paths.Contains(procPath)) {
					proc.Kill();
					proc.WaitForExit(3000);
				}
			}
			catch { }
			finally {
				proc.Dispose();
			}
		}
	}

	private static string? ReadToastAutoStartRegistry() {
		try {
			var psi = new ProcessStartInfo("reg.exe") {
				CreateNoWindow = true,
				UseShellExecute = false,
				RedirectStandardOutput = true
			};
			psi.ArgumentList.Add("query");
			psi.ArgumentList.Add(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run");
			psi.ArgumentList.Add("/v");
			psi.ArgumentList.Add("LaikoLimitasAgent");
			using var proc = Process.Start(psi);
			if (proc is null) return null;
			string output = proc.StandardOutput.ReadToEnd();
			proc.WaitForExit(3000);
			foreach (var line in output.Split('\n')) {
				int idx = line.IndexOf("REG_SZ", StringComparison.OrdinalIgnoreCase);
				if (idx >= 0) {
					return line[(idx + "REG_SZ".Length)..].Trim().Trim('"');
				}
			}
		}
		catch { }
		return null;
	}

	private static void UpdateToastAutoStartRegistry(string toastPath) {
		try {
			var psi = new ProcessStartInfo("reg.exe") {
				CreateNoWindow = true,
				UseShellExecute = false
			};
			psi.ArgumentList.Add("add");
			psi.ArgumentList.Add(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run");
			psi.ArgumentList.Add("/v");
			psi.ArgumentList.Add("LaikoLimitasAgent");
			psi.ArgumentList.Add("/t");
			psi.ArgumentList.Add("REG_SZ");
			psi.ArgumentList.Add("/d");
			psi.ArgumentList.Add($"\"{toastPath}\"");
			psi.ArgumentList.Add("/f");
			using var proc = Process.Start(psi);
			proc?.WaitForExit(5000);
		}
		catch { }
	}

	private static void ReplaceFileWithRetry(string sourcePath, string targetPath) {
		string tempTarget = targetPath + ".new";
		for (int attempt = 0; attempt < 10; attempt++) {
			try {
				File.Copy(sourcePath, tempTarget, overwrite: true);
				File.Move(tempTarget, targetPath, overwrite: true);
				return;
			}
			catch (IOException) when (attempt < 9) {
				TryDelete(tempTarget);
				Thread.Sleep(500);
			}
			catch (UnauthorizedAccessException) when (attempt < 9) {
				TryDelete(tempTarget);
				Thread.Sleep(500);
			}
		}
		TryDelete(tempTarget);
		throw new IOException($"Could not replace '{targetPath}' after multiple retries.");
	}

	private static string ComputeFileSha256(string path) {
		using var stream = File.OpenRead(path);
		return Convert.ToHexString(SHA256.HashData(stream));
	}

	private static bool IsFailedHash(string sha256) {
		lock (_stateLock) {
			_failedHashes ??= LoadFailedHashes();
			return _failedHashes.Contains(sha256);
		}
	}

	private static void RecordFailedHash(string sha256) {
		if (string.IsNullOrWhiteSpace(sha256)) return;
		lock (_stateLock) {
			_failedHashes ??= LoadFailedHashes();
			if (_failedHashes.Add(sha256)) {
				RecordFailedHashToFile(FailedHashesPath, sha256);
			}
		}
	}

	private static void RecordFailedHashToFile(string filePath, string sha256) {
		if (string.IsNullOrWhiteSpace(sha256)) return;
		try {
			string? dir = Path.GetDirectoryName(filePath);
			if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
			File.AppendAllText(filePath, sha256.ToUpperInvariant() + Environment.NewLine);
		}
		catch { }
	}

	private static HashSet<string> LoadFailedHashes() {
		var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		try {
			if (File.Exists(FailedHashesPath)) {
				foreach (var line in File.ReadAllLines(FailedHashesPath)) {
					string trimmed = line.Trim();
					if (!string.IsNullOrEmpty(trimmed)) set.Add(trimmed);
				}
			}
		}
		catch { }
		return set;
	}

	private static void CleanupStaging() {
		try {
			if (!Directory.Exists(StagingDir)) return;
			foreach (var file in Directory.GetFiles(StagingDir)) {
				TryDelete(file);
			}
		}
		catch { }
	}

	private static void TryDelete(string path) {
		try {
			if (File.Exists(path)) File.Delete(path);
		}
		catch { }
	}

	private static string? GetArgValue(string[] args, string flag) {
		for (int i = 0; i < args.Length - 1; i++) {
			if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase)) {
				return args[i + 1];
			}
		}
		return null;
	}

	private static void WriteUpdaterLog(string logPath, string message) {
		try {
			string? dir = Path.GetDirectoryName(logPath);
			if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
			File.AppendAllText(logPath, $"[{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}] {message}{Environment.NewLine}");
		}
		catch { }
	}
}
