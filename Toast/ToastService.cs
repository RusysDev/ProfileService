using ProfileService;
using System.Collections.Frozen;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Toast;

public class ToastService {
	private const uint StgmRead = 0x00000000;
	private const int MaxWinRtIdentifierLength = 64;

	public string Name { get; }
	public string Product { get; }

	private readonly FrozenDictionary<ToastIcon, string> _iconUris;
	private ToastNotifier? _notifier;

	public ToastService(string name, string product, bool registerShortcut = true) {
		Name = name;
		Product = product;
		if (registerShortcut) {
			Register();
		}
		_iconUris = ExtractIcons();
	}

	public void Show(string title, string msg = "") => Show(new ToastMessage(title, msg));

	public void Show(ToastMessage msg) {
		var binding = new XElement("binding", new XAttribute("template", "ToastGeneric"));

		binding.Add(new XElement("text", msg.Title ?? ""));
		if (!string.IsNullOrEmpty(msg.Message)) {
			binding.Add(new XElement("text", msg.Message));
		}

		if (msg.Icon is { } icon && _iconUris.TryGetValue(icon, out var iconUri)) {
			binding.Add(new XElement("image",
				new XAttribute("placement", "appLogoOverride"),
				new XAttribute("src", iconUri)));
		}

		var toastEl = new XElement("toast", new XElement("visual", binding));
		if (msg.Priority) {
			toastEl.SetAttributeValue("scenario", "alarm");
		}

		if (msg.Silent) {
			toastEl.Add(new XElement("audio", new XAttribute("silent", "true")));
		}
		else if (!string.IsNullOrWhiteSpace(msg.Sound)) {
			string soundSrc = msg.Sound.StartsWith("ms-winsoundevent:", StringComparison.OrdinalIgnoreCase)
				? msg.Sound
				: $"ms-winsoundevent:Notification.{msg.Sound}";
			toastEl.Add(new XElement("audio", new XAttribute("src", soundSrc)));
		}

		var xmlDoc = new XmlDocument();
		xmlDoc.LoadXml(toastEl.ToString(SaveOptions.DisableFormatting));

		var notification = new ToastNotification(xmlDoc);
		if (msg.Priority) {
			notification.Priority = ToastNotificationPriority.High;
		}
		if (!string.IsNullOrWhiteSpace(msg.Tag)) {
			notification.Tag = TruncateWinRtId(msg.Tag);
		}
		if (!string.IsNullOrWhiteSpace(msg.Group)) {
			notification.Group = TruncateWinRtId(msg.Group);
		}
		if (msg.ExpirationSeconds is > 0) {
			notification.ExpirationTime = DateTimeOffset.Now.AddSeconds(msg.ExpirationSeconds.Value);
		}

		try {
			(_notifier ??= ToastNotificationManager.CreateToastNotifier(Product)).Show(notification);
		}
		catch (COMException) {
			// Recreate notifier once if Windows Notification Platform / Explorer restarted
			_notifier = ToastNotificationManager.CreateToastNotifier(Product);
			_notifier.Show(notification);
		}
	}

	private static string TruncateWinRtId(string value) =>
		value.Length <= MaxWinRtIdentifierLength ? value : value[..MaxWinRtIdentifierLength];

	private static FrozenDictionary<ToastIcon, string> ExtractIcons() {
		var result = new Dictionary<ToastIcon, string>();
		string cacheDir = Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
			"RusysDev",
			"LaikoLimitas",
			"images");

		try {
			Directory.CreateDirectory(cacheDir);
		}
		catch {
			return result.ToFrozenDictionary();
		}

		var assembly = Assembly.GetExecutingAssembly();
		foreach (var icon in Enum.GetValues<ToastIcon>()) {
			string fileName = $"{icon.ToString().ToLowerInvariant()}.png";
			string resourceName = $"images/{fileName}";
			string targetPath = Path.Combine(cacheDir, fileName);

			try {
				using var stream = assembly.GetManifestResourceStream(resourceName);
				if (stream is not null) {
					if (!File.Exists(targetPath) || new FileInfo(targetPath).Length != stream.Length) {
						using var fs = File.Create(targetPath);
						stream.CopyTo(fs);
					}
					result[icon] = new Uri(targetPath).AbsoluteUri;
					continue;
				}

				string fallbackPath = Path.Combine(AppContext.BaseDirectory, "images", fileName);
				if (File.Exists(fallbackPath)) {
					result[icon] = new Uri(fallbackPath).AbsoluteUri;
				}
			}
			catch {
				// Best-effort icon extraction; toast still displays without icon
			}
		}

		return result.ToFrozenDictionary();
	}

	private void Register() {
		string? exe = Environment.ProcessPath;
		if (string.IsNullOrEmpty(exe)) return;

		string programsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs");
		Directory.CreateDirectory(programsDir);
		string shortcutPath = Path.Combine(programsDir, $"{Name}.lnk");

		if (File.Exists(shortcutPath) && IsShortcutUpToDate(shortcutPath, exe, Product)) {
			return;
		}

		var link = (IShellLinkW)new ShellLink();
		try {
			link.SetPath(exe);
			link.SetWorkingDirectory(Path.GetDirectoryName(exe) ?? "");
			link.SetDescription(Name);

			var store = (IPropertyStore)link;
			var key = PROPERTYKEY.AppUserModel_ID;
			var pv = new PropVariant(Product);
			try {
				store.SetValue(ref key, ref pv);
				store.Commit();
			}
			finally {
				pv.Dispose();
			}

			((IPersistFile)link).Save(shortcutPath, true);
		}
		finally {
			Marshal.ReleaseComObject(link);
		}
	}

	private static bool IsShortcutUpToDate(string shortcutPath, string expectedExe, string expectedAumid) {
		var link = (IShellLinkW)new ShellLink();
		try {
			((IPersistFile)link).Load(shortcutPath, StgmRead);
			var pathBuf = new StringBuilder(260);
			link.GetPath(pathBuf, pathBuf.Capacity, IntPtr.Zero, 0);
			if (!string.Equals(pathBuf.ToString(), expectedExe, StringComparison.OrdinalIgnoreCase)) {
				return false;
			}

			var store = (IPropertyStore)link;
			var key = PROPERTYKEY.AppUserModel_ID;
			store.GetValue(ref key, out var pv);
			try {
				return string.Equals(pv.GetString(), expectedAumid, StringComparison.Ordinal);
			}
			finally {
				pv.Dispose();
			}
		}
		catch {
			return false;
		}
		finally {
			Marshal.ReleaseComObject(link);
		}
	}

	[DllImport("ole32.dll")]
	private static extern int PropVariantClear(ref PropVariant pvar);

	[ComImport, Guid("00021401-0000-0000-C000-000000000046")]
	private class ShellLink { }

	[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
	private interface IShellLinkW {
		void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder f, int c, IntPtr p, uint f2);
		void GetIDList(out IntPtr p); void SetIDList(IntPtr p);
		void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder n, int c);
		void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string n);
		void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder d, int c);
		void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string d);
		void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder a, int c);
		void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string a);
		void GetHotkey(out short h); void SetHotkey(short h);
		void GetShowCmd(out int s); void SetShowCmd(int s);
		void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder i, int c, out int idx);
		void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string i, int idx);
		void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string p, uint r);
		void Resolve(IntPtr h, uint f);
		void SetPath([MarshalAs(UnmanagedType.LPWStr)] string p);
	}

	[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
	private interface IPropertyStore {
		void GetCount(out uint c);
		void GetAt(uint i, out PROPERTYKEY p);
		void GetValue(ref PROPERTYKEY k, out PropVariant v);
		void SetValue(ref PROPERTYKEY k, ref PropVariant v);
		void Commit();
	}

	[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010b-0000-0000-C000-000000000046")]
	private interface IPersistFile {
		void GetClassID(out Guid pClassID);
		void IsDirty();
		void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
		void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
		void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
		void GetCurFile([Out, MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
	}

	[StructLayout(LayoutKind.Sequential, Pack = 4)]
	private struct PROPERTYKEY {
		public Guid fmtid;
		public uint pid;
		public static readonly PROPERTYKEY AppUserModel_ID = new() {
			fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"),
			pid = 5
		};
	}

	[StructLayout(LayoutKind.Explicit, Size = 24)]
	private struct PropVariant : IDisposable {
		private const short VtLpwstr = 31;

		[FieldOffset(0)] public short vt;
		[FieldOffset(8)] public IntPtr pwszVal;

		public PropVariant(string str) {
			vt = VtLpwstr;
			pwszVal = Marshal.StringToCoTaskMemUni(str);
		}

		public readonly string? GetString() =>
			vt == VtLpwstr && pwszVal != IntPtr.Zero ? Marshal.PtrToStringUni(pwszVal) : null;

		public void Dispose() {
			_ = PropVariantClear(ref this);
		}
	}
}
