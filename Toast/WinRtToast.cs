using System.Runtime.InteropServices;

namespace Toast;

/// <summary>
/// Minimal direct WinRT COM interop for Windows Toast notifications without pulling in Microsoft.Windows.SDK.NET.dll.
/// All IIDs and vtable slots match Windows.Foundation.UniversalApiContract / FoundationContract ABI.
/// </summary>
internal static unsafe class WinRtToast {
	private static readonly Guid IidIXmlDocument = new("f7f3a506-1e87-42d6-bcfb-b8c809fa5494");
	private static readonly Guid IidIXmlDocumentIO = new("6cd0e74e-ee65-4489-9ebf-ca43e87ba637");
	private static readonly Guid IidIToastNotification2 = new("9dfb9fd1-143a-490e-90bf-b9fba7132de7");
	private static readonly Guid IidIToastNotification4 = new("15154935-28ea-4727-88e9-c58680e2d118");
	private static readonly Guid IidIToastNotificationFactory = new("04124b20-82c6-4229-b109-fd9ed4662b53");
	private static readonly Guid IidIToastNotificationManagerStatics = new("50ac103f-d235-4598-bbef-98fe4d1a3ad4");
	private static readonly Guid IidIPropertyValueStatics = new("629bdbc8-d932-4ff4-96b9-8d96c5c1e858");
	private static readonly Guid IidIReferenceDateTime = new("5541d8a7-497c-5aa4-86fc-7713adbf2a2c");

	private const int ToastNotificationPriorityHigh = 1;

	// Pin the process-wide Multi-Threaded Apartment so all ThreadPool threads after `await`
	// participate in the implicit MTA and cached agile WinRT pointers remain valid.
	private static readonly nint MtaCookie = InitMta();

	private static nint InitMta() {
		_ = CoIncrementMTAUsage(out nint cookie);
		return cookie;
	}

	private static void EnsureMta() => _ = MtaCookie;

	public static WinRtToastNotifier CreateNotifier(string appUserModelId) {
		EnsureMta();

		using var mgr = GetActivationFactory("Windows.UI.Notifications.ToastNotificationManager", IidIToastNotificationManagerStatics);
		using var appId = new HString(appUserModelId);

		nint notifierPtr = 0;
		// IToastNotificationManagerStatics::CreateToastNotifierWithId (vtable slot 7)
		int hr = ((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)(*(nint**)mgr.Ptr)[7])(mgr.Ptr, appId.Handle, &notifierPtr);
		ThrowIfFailed(hr);

		return new WinRtToastNotifier(notifierPtr);
	}

	public static ComPtr CreateNotification(
		string xml,
		bool highPriority,
		string? tag,
		string? group,
		DateTimeOffset? expirationTime) {
		EnsureMta();

		using var xmlInspectable = ActivateInstance("Windows.Data.Xml.Dom.XmlDocument");
		using (var xmlIo = xmlInspectable.QueryInterface(IidIXmlDocumentIO))
		using (var xmlStr = new HString(xml)) {
			// IXmlDocumentIO::LoadXml (vtable slot 6)
			int hr = ((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)xmlIo.Ptr)[6])(xmlIo.Ptr, xmlStr.Handle);
			ThrowIfFailed(hr);
		}

		nint toastPtr = 0;
		using (var xmlDoc = xmlInspectable.QueryInterface(IidIXmlDocument))
		using (var factory = GetActivationFactory("Windows.UI.Notifications.ToastNotification", IidIToastNotificationFactory)) {
			// IToastNotificationFactory::CreateToastNotification (vtable slot 6) -> returns IToastNotification*
			int hr = ((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)(*(nint**)factory.Ptr)[6])(factory.Ptr, xmlDoc.Ptr, &toastPtr);
			ThrowIfFailed(hr);
		}

		var toast = new ComPtr(toastPtr);
		try {
			if (highPriority && toast.TryQueryInterface(IidIToastNotification4, out var toast4)) {
				using (toast4) {
					// IToastNotification4::put_Priority (vtable slot 9)
					int hr = ((delegate* unmanaged[Stdcall]<nint, int, int>)(*(nint**)toast4.Ptr)[9])(toast4.Ptr, ToastNotificationPriorityHigh);
					ThrowIfFailed(hr);
				}
			}

			if (!string.IsNullOrWhiteSpace(tag) || !string.IsNullOrWhiteSpace(group)) {
				using var toast2 = toast.QueryInterface(IidIToastNotification2);
				if (!string.IsNullOrWhiteSpace(tag)) {
					using var tagStr = new HString(tag);
					// IToastNotification2::put_Tag (vtable slot 6)
					int hr = ((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)toast2.Ptr)[6])(toast2.Ptr, tagStr.Handle);
					ThrowIfFailed(hr);
				}
				if (!string.IsNullOrWhiteSpace(group)) {
					using var groupStr = new HString(group);
					// IToastNotification2::put_Group (vtable slot 8)
					int hr = ((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)toast2.Ptr)[8])(toast2.Ptr, groupStr.Handle);
					ThrowIfFailed(hr);
				}
			}

			if (expirationTime is { } expiry) {
				using var dateRef = CreateBoxedDateTime(expiry);
				// IToastNotification::put_ExpirationTime (vtable slot 7)
				int hr = ((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)toast.Ptr)[7])(toast.Ptr, dateRef.Ptr);
				ThrowIfFailed(hr);
			}

			return toast;
		}
		catch {
			toast.Dispose();
			throw;
		}
	}

	internal static void Show(nint notifierPtr, nint toastPtr) {
		// IToastNotifier::Show (vtable slot 6)
		int hr = ((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)notifierPtr)[6])(notifierPtr, toastPtr);
		ThrowIfFailed(hr);
	}

	private static ComPtr CreateBoxedDateTime(DateTimeOffset value) {
		using var propFactory = GetActivationFactory("Windows.Foundation.PropertyValue", IidIPropertyValueStatics);

		// Windows.Foundation.DateTime.UniversalTime is 100-ns ticks since 1601-01-01T00:00:00Z (same as FILETIME)
		long universalTime = value.ToFileTime();
		nint propValPtr = 0;

		// IPropertyValueStatics::CreateDateTime (vtable slot 21)
		int hr = ((delegate* unmanaged[Stdcall]<nint, long, nint*, int>)(*(nint**)propFactory.Ptr)[21])(propFactory.Ptr, universalTime, &propValPtr);
		ThrowIfFailed(hr);

		using var propVal = new ComPtr(propValPtr);
		return propVal.QueryInterface(IidIReferenceDateTime);
	}

	private static ComPtr ActivateInstance(string className) {
		using var classId = new HString(className);
		int hr = RoActivateInstance(classId.Handle, out nint instance);
		ThrowIfFailed(hr);
		return new ComPtr(instance);
	}

	private static ComPtr GetActivationFactory(string className, Guid iid) {
		using var classId = new HString(className);
		int hr = RoGetActivationFactory(classId.Handle, &iid, out nint factory);
		ThrowIfFailed(hr);
		return new ComPtr(factory);
	}

	private static void ThrowIfFailed(int hr) {
		if (hr < 0) {
			Marshal.ThrowExceptionForHR(hr);
		}
	}

	internal readonly ref struct ComPtr {
		public nint Ptr { get; }

		public ComPtr(nint ptr) => Ptr = ptr;

		public ComPtr QueryInterface(Guid iid) {
			int hr = Marshal.QueryInterface(Ptr, ref iid, out nint ppv);
			ThrowIfFailed(hr);
			return new ComPtr(ppv);
		}

		public bool TryQueryInterface(Guid iid, out ComPtr result) {
			int hr = Marshal.QueryInterface(Ptr, ref iid, out nint ppv);
			if (hr >= 0 && ppv != 0) {
				result = new ComPtr(ppv);
				return true;
			}
			result = default;
			return false;
		}

		public void Dispose() {
			if (Ptr != 0) {
				Marshal.Release(Ptr);
			}
		}
	}

	private readonly ref struct HString {
		public nint Handle { get; }

		public HString(string value) {
			if (string.IsNullOrEmpty(value)) {
				Handle = 0;
				return;
			}

			fixed (char* ptr = value) {
				int hr = WindowsCreateString(ptr, (uint)value.Length, out nint handle);
				ThrowIfFailed(hr);
				Handle = handle;
			}
		}

		public void Dispose() {
			if (Handle != 0) {
				_ = WindowsDeleteString(Handle);
			}
		}
	}

	[DllImport("api-ms-win-core-com-l1-1-0.dll", ExactSpelling = true)]
	private static extern int CoIncrementMTAUsage(out nint cookie);

	[DllImport("api-ms-win-core-winrt-l1-1-0.dll", ExactSpelling = true)]
	private static extern int RoActivateInstance(nint activatableClassId, out nint instance);

	[DllImport("api-ms-win-core-winrt-l1-1-0.dll", ExactSpelling = true)]
	private static extern int RoGetActivationFactory(nint activatableClassId, Guid* iid, out nint factory);

	[DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", ExactSpelling = true)]
	private static extern int WindowsCreateString(char* sourceString, uint length, out nint hstring);

	[DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", ExactSpelling = true)]
	private static extern int WindowsDeleteString(nint hstring);
}

internal sealed class WinRtToastNotifier : IDisposable {
	private nint _ptr;

	public WinRtToastNotifier(nint ptr) => _ptr = ptr;

	public void Show(in WinRtToast.ComPtr toast) {
		nint ptr = Volatile.Read(ref _ptr);
		ObjectDisposedException.ThrowIf(ptr == 0, this);
		WinRtToast.Show(ptr, toast.Ptr);
	}

	public void Dispose() {
		Release();
		GC.SuppressFinalize(this);
	}

	~WinRtToastNotifier() => Release();

	private void Release() {
		nint ptr = Interlocked.Exchange(ref _ptr, 0);
		if (ptr != 0) {
			Marshal.Release(ptr);
		}
	}
}
