using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace ProfileService;

/// <summary>
/// Stores and retrieves the ProfileService API secret in Windows LSA Private Data
/// (<c>HKLM\SECURITY\Policy\Secrets\L$ProfileService_ApiKey</c>), accessible only to
/// <c>NT AUTHORITY\SYSTEM</c> and <c>BUILTIN\Administrators</c>.
/// </summary>
internal static class SecretStore {
	public const string SecretKeyName = "L$ProfileService_ApiKey";
	private const int MaxSecretBytes = 4096;

	private const uint PolicyGetPrivateInformation = 0x00000004;
	private const uint PolicyCreateSecret = 0x00000020;

	private const uint StatusSuccess = 0x00000000;
	private const uint StatusObjectNameNotFound = 0xC0000034;

	public static bool IsSupported => OperatingSystem.IsWindows();

	public static string? TryGet() {
		if (!OperatingSystem.IsWindows()) {
			return null;
		}
		try {
			return GetWindows();
		}
		catch {
			return null;
		}
	}

	public static bool TrySet(string secret) {
		if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(secret)) {
			return false;
		}
		try {
			SetWindows(secret);
			return true;
		}
		catch {
			return false;
		}
	}

	public static void Set(string secret) {
		if (!OperatingSystem.IsWindows()) {
			throw new PlatformNotSupportedException("Windows LSA secret storage is only supported on Windows.");
		}
		ArgumentException.ThrowIfNullOrWhiteSpace(secret);
		SetWindows(secret);
	}

	public static void Delete() {
		if (!OperatingSystem.IsWindows()) {
			throw new PlatformNotSupportedException("Windows LSA secret storage is only supported on Windows.");
		}
		DeleteWindows();
	}

	/// <summary>
	/// CLI entry point for <c>ProfileService.exe --set-secret</c>.
	/// Reads the secret from standard input (or masked interactive prompt) and stores it in Windows LSA Secrets.
	/// </summary>
	public static int RunSetSecret(string[] args) {
		if (!OperatingSystem.IsWindows()) {
			Console.Error.WriteLine("--set-secret is only supported on Windows.");
			return 1;
		}

		if (args.Length > 1) {
			Console.Error.WriteLine("Do not pass the secret as a command-line argument; provide it via standard input.");
			return 1;
		}

		try {
			string secret = ReadSecretFromInput();
			if (string.IsNullOrWhiteSpace(secret)) {
				Console.Error.WriteLine("Server secret key cannot be empty.");
				return 1;
			}

			SetWindows(secret);

			string? roundTrip = GetWindows();
			if (!string.Equals(roundTrip, secret, StringComparison.Ordinal)) {
				Console.Error.WriteLine("LSA secret verification check failed after write.");
				return 1;
			}

			return 0;
		}
		catch (Exception ex) {
			Console.Error.WriteLine($"Failed to store secret in Windows LSA: {ex.Message}");
			return 1;
		}
	}

	/// <summary>
	/// CLI entry point for <c>ProfileService.exe --delete-secret</c>.
	/// Removes the stored API secret from Windows LSA Secrets.
	/// </summary>
	public static int RunDeleteSecret() {
		if (!OperatingSystem.IsWindows()) {
			Console.Error.WriteLine("--delete-secret is only supported on Windows.");
			return 1;
		}

		try {
			DeleteWindows();
			return 0;
		}
		catch (Exception ex) {
			Console.Error.WriteLine($"Failed to delete secret from Windows LSA: {ex.Message}");
			return 1;
		}
	}

	private static string ReadSecretFromInput() {
		if (Console.IsInputRedirected) {
			using var reader = new StreamReader(
				Console.OpenStandardInput(),
				Encoding.UTF8,
				detectEncodingFromByteOrderMarks: true);
			return reader.ReadToEnd().Trim();
		}

		Console.Write("Enter server secret key (X-API-Key): ");
		var sb = new StringBuilder();
		while (true) {
			var key = Console.ReadKey(intercept: true);
			if (key.Key == ConsoleKey.Enter) {
				Console.WriteLine();
				return sb.ToString().Trim();
			}
			if (key.Key == ConsoleKey.Escape) {
				Console.WriteLine();
				return string.Empty;
			}
			if (key.Key == ConsoleKey.Backspace) {
				if (sb.Length > 0) {
					sb.Length--;
					Console.Write("\b \b");
				}
			}
			else if (!char.IsControl(key.KeyChar)) {
				sb.Append(key.KeyChar);
				Console.Write('*');
			}
		}
	}

	[SupportedOSPlatform("windows")]
	private static string? GetWindows() {
		IntPtr policyHandle = IntPtr.Zero;
		LSA_UNICODE_STRING keyName = default;
		IntPtr privateDataPtr = IntPtr.Zero;
		try {
			policyHandle = OpenLocalPolicy(PolicyGetPrivateInformation);
			keyName = AllocLsaString(SecretKeyName);

			uint status = LsaRetrievePrivateData(policyHandle, ref keyName, out privateDataPtr);
			if (status == StatusObjectNameNotFound) {
				return null;
			}
			if (status != StatusSuccess) {
				throw CreateLsaException("LsaRetrievePrivateData", status);
			}
			if (privateDataPtr == IntPtr.Zero) {
				return null;
			}

			var data = Marshal.PtrToStructure<LSA_UNICODE_STRING>(privateDataPtr);
			if (data.Buffer == IntPtr.Zero || data.Length == 0) {
				return null;
			}
			return Marshal.PtrToStringUni(data.Buffer, data.Length / sizeof(char));
		}
		finally {
			if (privateDataPtr != IntPtr.Zero) {
				_ = LsaFreeMemory(privateDataPtr);
			}
			FreeLsaString(ref keyName);
			if (policyHandle != IntPtr.Zero) {
				_ = LsaClose(policyHandle);
			}
		}
	}

	[SupportedOSPlatform("windows")]
	private static void SetWindows(string secret) {
		IntPtr policyHandle = IntPtr.Zero;
		LSA_UNICODE_STRING keyName = default;
		LSA_UNICODE_STRING privateData = default;
		try {
			policyHandle = OpenLocalPolicy(PolicyCreateSecret);
			keyName = AllocLsaString(SecretKeyName);
			privateData = AllocLsaString(secret);

			uint status = LsaStorePrivateData(policyHandle, ref keyName, ref privateData);
			if (status != StatusSuccess) {
				throw CreateLsaException("LsaStorePrivateData", status);
			}
		}
		finally {
			FreeLsaString(ref privateData);
			FreeLsaString(ref keyName);
			if (policyHandle != IntPtr.Zero) {
				_ = LsaClose(policyHandle);
			}
		}
	}

	[SupportedOSPlatform("windows")]
	private static void DeleteWindows() {
		IntPtr policyHandle = IntPtr.Zero;
		LSA_UNICODE_STRING keyName = default;
		try {
			policyHandle = OpenLocalPolicy(PolicyCreateSecret);
			keyName = AllocLsaString(SecretKeyName);

			uint status = LsaDeletePrivateData(policyHandle, ref keyName, IntPtr.Zero);
			if (status != StatusSuccess && status != StatusObjectNameNotFound) {
				throw CreateLsaException("LsaStorePrivateData(delete)", status);
			}
		}
		finally {
			FreeLsaString(ref keyName);
			if (policyHandle != IntPtr.Zero) {
				_ = LsaClose(policyHandle);
			}
		}
	}

	[SupportedOSPlatform("windows")]
	private static IntPtr OpenLocalPolicy(uint desiredAccess) {
		var attrs = new LSA_OBJECT_ATTRIBUTES();
		uint status = LsaOpenPolicy(IntPtr.Zero, ref attrs, desiredAccess, out IntPtr policyHandle);
		if (status != StatusSuccess) {
			throw CreateLsaException("LsaOpenPolicy", status);
		}
		return policyHandle;
	}

	private static LSA_UNICODE_STRING AllocLsaString(string value) {
		int byteLen = value.Length * sizeof(char);
		if (byteLen > MaxSecretBytes) {
			throw new ArgumentOutOfRangeException(nameof(value), $"Secret exceeds maximum LSA length of {MaxSecretBytes} bytes.");
		}
		IntPtr buffer = Marshal.StringToHGlobalUni(value);
		return new LSA_UNICODE_STRING {
			Length = (ushort)byteLen,
			MaximumLength = (ushort)(byteLen + sizeof(char)),
			Buffer = buffer
		};
	}

	private static void FreeLsaString(ref LSA_UNICODE_STRING lsaStr) {
		if (lsaStr.Buffer != IntPtr.Zero) {
			if (lsaStr.MaximumLength > 0) {
				Marshal.Copy(new byte[lsaStr.MaximumLength], 0, lsaStr.Buffer, lsaStr.MaximumLength);
			}
			Marshal.FreeHGlobal(lsaStr.Buffer);
			lsaStr.Buffer = IntPtr.Zero;
			lsaStr.Length = 0;
			lsaStr.MaximumLength = 0;
		}
	}

	[SupportedOSPlatform("windows")]
	private static Win32Exception CreateLsaException(string operation, uint ntStatus) {
		uint win32Error = LsaNtStatusToWinError(ntStatus);
		var baseEx = new Win32Exception((int)win32Error);
		return new Win32Exception((int)win32Error, $"{operation} failed (NTSTATUS=0x{ntStatus:X8}, Win32={win32Error}): {baseEx.Message}");
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct LSA_UNICODE_STRING {
		public ushort Length;
		public ushort MaximumLength;
		public IntPtr Buffer;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct LSA_OBJECT_ATTRIBUTES {
		public uint Length;
		public IntPtr RootDirectory;
		public IntPtr ObjectName;
		public uint Attributes;
		public IntPtr SecurityDescriptor;
		public IntPtr SecurityQualityOfService;
	}

	[DllImport("advapi32.dll", SetLastError = false)]
	private static extern uint LsaOpenPolicy(
		IntPtr SystemName,
		ref LSA_OBJECT_ATTRIBUTES ObjectAttributes,
		uint DesiredAccess,
		out IntPtr PolicyHandle);

	[DllImport("advapi32.dll", SetLastError = false)]
	private static extern uint LsaStorePrivateData(
		IntPtr PolicyHandle,
		ref LSA_UNICODE_STRING KeyName,
		ref LSA_UNICODE_STRING PrivateData);

	[DllImport("advapi32.dll", SetLastError = false, EntryPoint = "LsaStorePrivateData")]
	private static extern uint LsaDeletePrivateData(
		IntPtr PolicyHandle,
		ref LSA_UNICODE_STRING KeyName,
		IntPtr PrivateData);

	[DllImport("advapi32.dll", SetLastError = false)]
	private static extern uint LsaRetrievePrivateData(
		IntPtr PolicyHandle,
		ref LSA_UNICODE_STRING KeyName,
		out IntPtr PrivateData);

	[DllImport("advapi32.dll", SetLastError = false)]
	private static extern uint LsaFreeMemory(IntPtr Buffer);

	[DllImport("advapi32.dll", SetLastError = false)]
	private static extern uint LsaClose(IntPtr ObjectHandle);

	[DllImport("advapi32.dll", SetLastError = false)]
	private static extern uint LsaNtStatusToWinError(uint Status);
}
