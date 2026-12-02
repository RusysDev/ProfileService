using ProfileService;
using System.IO.Pipes;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Toast;

const int MaxMessageBytes = 64 * 1024;
const int ReadTimeoutMs = 5000;
const long MaxLogBytes = 256 * 1024;

var assembly = Assembly.GetExecutingAssembly();
string title = assembly.GetCustomAttribute<AssemblyTitleAttribute>()?.Title ?? "Laiko Limitas";
string aumid = assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product ?? "RusysDev.LaikoLimitas.0.3";

if (args.Length > 0 && args[0].Equals("--test", StringComparison.OrdinalIgnoreCase)) {
	var testMsg = new ToastMessage(
		args.Length > 1 ? args[1] : title,
		args.Length > 2 ? args[2] : "Testinis pranešimas") {
		Icon = args.Length > 3 && Enum.TryParse<ToastIcon>(args[3], ignoreCase: true, out var parsedIcon)
			? parsedIcon
			: ToastIcon.Info,
		Priority = false
	};
	new ToastService(title, aumid).Show(testMsg);
	return;
}

string pipeName = ToastPipe.GetPipeName(Environment.UserName);
string mutexName = ToastPipe.GetMutexName(Environment.UserName);

using var mutex = new Mutex(initiallyOwned: true, mutexName, out bool isNewInstance);
if (!isNewInstance) {
	var runningMsg = new ToastMessage("Programa paleista", "") {
		Icon = ToastIcon.Info,
		Priority = false
	};

	if (!TryForwardToRunningInstance(pipeName, runningMsg)) {
		try {
			new ToastService(title, aumid, registerShortcut: false).Show(runningMsg);
		}
		catch (Exception ex) {
			LogError("Failed to display duplicate-instance toast", ex);
		}
	}
	return;
}

try {
	using var shutdownCts = new CancellationTokenSource();
	AppDomain.CurrentDomain.ProcessExit += (_, _) => shutdownCts.Cancel();
	Console.CancelKeyPress += (_, e) => {
		e.Cancel = true;
		shutdownCts.Cancel();
	};

	ToastService toast;
	try {
		toast = new ToastService(title, aumid);
	}
	catch (Exception ex) {
		LogError("Failed to initialize ToastService with shortcut registration; retrying without registration", ex);
		toast = new ToastService(title, aumid, registerShortcut: false);
	}

	using var server = NamedPipeServerStreamAcl.Create(
		pipeName,
		PipeDirection.In,
		maxNumberOfServerInstances: 1,
		PipeTransmissionMode.Byte,
		PipeOptions.Asynchronous,
		inBufferSize: 4096,
		outBufferSize: 0,
		CreatePipeSecurity());

	byte[] readBuffer = new byte[4096];

	while (!shutdownCts.IsCancellationRequested) {
		try {
			await server.WaitForConnectionAsync(shutdownCts.Token);
		}
		catch (OperationCanceledException) {
			break;
		}
		catch (Exception ex) {
			LogError("Pipe WaitForConnectionAsync failed", ex);
			await Task.Delay(500, shutdownCts.Token);
			continue;
		}

		try {
			var msg = await ReadMessageAsync(server, readBuffer, MaxMessageBytes, TimeSpan.FromMilliseconds(ReadTimeoutMs), shutdownCts.Token);
			if (msg is not null) {
				toast.Show(msg);
			}
		}
		catch (OperationCanceledException) when (shutdownCts.IsCancellationRequested) {
			break;
		}
		catch (Exception ex) {
			LogError("Failed to process incoming toast message", ex);
		}
		finally {
			try {
				if (server.IsConnected) {
					server.Disconnect();
				}
			}
			catch { }
		}
	}
}
catch (OperationCanceledException) { }
catch (Exception ex) {
	LogError("Fatal error in Toast daemon", ex);
}
finally {
	try { mutex.ReleaseMutex(); } catch { }
	GC.KeepAlive(mutex);
}

static PipeSecurity CreatePipeSecurity() {
	var security = new PipeSecurity();

	using var identity = WindowsIdentity.GetCurrent();
	if (identity.User is not null) {
		security.AddAccessRule(new PipeAccessRule(
			identity.User,
			PipeAccessRights.FullControl,
			AccessControlType.Allow));
	}

	security.AddAccessRule(new PipeAccessRule(
		new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
		PipeAccessRights.ReadWrite,
		AccessControlType.Allow));

	security.AddAccessRule(new PipeAccessRule(
		new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
		PipeAccessRights.ReadWrite,
		AccessControlType.Allow));

	return security;
}

static async Task<ToastMessage?> ReadMessageAsync(
	NamedPipeServerStream server,
	byte[] readBuffer,
	int maxBytes,
	TimeSpan timeout,
	CancellationToken shutdownToken) {
	using var readCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
	readCts.CancelAfter(timeout);

	using var ms = new MemoryStream();
	int total = 0;

	while (true) {
		int read = await server.ReadAsync(readBuffer, readCts.Token);
		if (read == 0) break;

		total += read;
		if (total > maxBytes) {
			throw new InvalidDataException($"Toast payload exceeded {maxBytes} bytes.");
		}
		ms.Write(readBuffer, 0, read);
	}

	if (total == 0) return null;

	ms.Position = 0;
	return JsonSerializer.Deserialize(ms, ToastJsonContext.Default.ToastMessage);
}

static bool TryForwardToRunningInstance(string pipeName, ToastMessage msg) {
	try {
		using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
		client.Connect(1000);
		JsonSerializer.Serialize(client, msg, ToastJsonContext.Default.ToastMessage);
		return true;
	}
	catch {
		return false;
	}
}

static void LogError(string context, Exception ex) {
	try {
		string logDir = Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
			"RusysDev",
			"LaikoLimitas");
		Directory.CreateDirectory(logDir);
		string logFile = Path.Combine(logDir, "error.log");

		if (File.Exists(logFile) && new FileInfo(logFile).Length > MaxLogBytes) {
			File.WriteAllText(logFile, "");
		}

		File.AppendAllText(logFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {context}: {ex.GetType().Name}: {ex.Message}{Environment.NewLine}");
	}
	catch { }
}
