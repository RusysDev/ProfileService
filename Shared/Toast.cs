using System.Text.Json.Serialization;

namespace ProfileService;

public enum ToastIcon { Info, TimeRem, TimeAdd, Lock, Unlock }

public class ToastMessage {
	public string Title { get; set; }
	public string Message { get; set; }
	public ToastIcon? Icon { get; set; }
	public string? Sound { get; set; }
	public bool Silent { get; set; }
	public bool Priority { get; set; } = true;
	public string? Tag { get; set; }
	public string? Group { get; set; }
	public int? ExpirationSeconds { get; set; }

	public ToastMessage() {
		Title = "";
		Message = "";
	}

	public ToastMessage(string title, string? msg = "") {
		Title = title;
		Message = msg ?? "";
	}

	public ToastMessage Clone() => new(Title, Message) {
		Icon = Icon,
		Sound = Sound,
		Silent = Silent,
		Priority = Priority,
		Tag = Tag,
		Group = Group,
		ExpirationSeconds = ExpirationSeconds
	};
}

public static class ToastPipe {
	public static string GetPipeName(string username) => $"local\\ToastPipe_{username.ToLowerInvariant()}";
	public static string GetMutexName(string username) => $"Local\\LaikoLimitas_{username.ToLowerInvariant()}";
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ToastMessage))]
public sealed partial class ToastJsonContext : JsonSerializerContext { }
