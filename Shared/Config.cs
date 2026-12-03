using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ProfileService;

public class Tick
{
	public string? Host { get; set; }
	public string? User { get; set; }
	public int Time { get; set; }
}

public class Daily : Day
{
	private int _remain;

	public bool Locked => Remain <= 0 || !IsWithinSchedule(TimeOnly.FromDateTime(DateTime.Now));

	public int Limit { get; set; }

	public int Remain
	{
		get => _remain;
		set => _remain = value < 0 ? 0 : value;
	}

	public int? Incr { get; set; }
	public int Ticks { get; set; }
	public ToastMessage? Message { get; set; }

	public Daily() { }

	public Daily(Day day)
	{
		int sec = Math.Max(0, day.Time) * 60;
		Time = day.Time;
		Limit = sec;
		Remain = sec;
		Start = day.Start;
		End = day.End;
	}

	public bool IsWithinSchedule(TimeOnly now) =>
		Start <= End
			? now >= Start && now <= End
			: now >= Start || now <= End;

	public Daily Clone() => new()
	{
		Time = Time,
		Start = Start,
		End = End,
		Limit = Limit,
		Remain = Remain,
		Incr = Incr,
		Ticks = Ticks,
		Message = Message?.Clone()
	};

	public void SetLimit(Day day)
	{
		int sec = Math.Max(0, day.Time) * 60;
		int incr = sec - Limit;
		Incr = incr;
		Limit = sec;
		Remain = Math.Max(0, Remain + incr);
		Start = day.Start;
		End = day.End;

		if (incr > 0 && Remain > 0)
		{
			int minutes = incr / 60;
			Message = new ToastMessage("Pridėta laiko", FormatMinutesLt(minutes)) { Icon = ToastIcon.TimeAdd };
		}
	}

	private static string FormatMinutesLt(int minutes)
	{
		int mod100 = minutes % 100;
		int mod10 = minutes % 10;
		string unit = (mod100 is >= 11 and <= 19 || mod10 == 0)
			? "minučių"
			: mod10 == 1 ? "minutė" : "minutės";
		return $"{minutes} {unit}";
	}
}

public class SessionUsers : Dictionary<string, Daily>
{
	[JsonIgnore]
	public string Date { get; set; } = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

	public SessionUsers() : base(StringComparer.OrdinalIgnoreCase) { }
	public SessionUsers(int capacity) : base(capacity, StringComparer.OrdinalIgnoreCase) { }
	public SessionUsers(IDictionary<string, Daily> dictionary) : base(dictionary, StringComparer.OrdinalIgnoreCase) { }

	public SessionUsers Clone()
	{
		var copy = new SessionUsers(Count) { Date = Date };
		foreach (var kv in this)
		{
			copy[kv.Key] = kv.Value.Clone();
		}
		return copy;
	}

	public static SessionUsers GetFromFile(string date) =>
		LoadFromFile(Path.Combine(AppContext.BaseDirectory, "log", $"{date}.json"), date);

	public static SessionUsers LoadFromFile(string filePath, string date)
	{
		SessionUsers? ret = null;
		if (File.Exists(filePath))
		{
			try
			{
				ret = JsonSerializer.Deserialize(File.ReadAllText(filePath), SharedFileJsonContext.Default.SessionUsers);
			}
			catch { }
		}
		ret ??= [];
		ret.Date = date;
		return ret;
	}
}

public class ServerConfig
{
	public string UserName { get; set; } = "test";
	public string UserPass { get; set; } = "test";
	public int Port { get; set; } = 5404;
	public ClientConfig Client { get; set; } = new();
}

public class ClientConfig
{
	public string ServerHost { get; set; } = "http://localhost:5404";
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string ServerSecret { get; set; } = "";
	public string ServiceName { get; set; } = "WinProfService";
	public string ServiceDisplayName { get; set; } = "Windows Profile Service";
	public string ServicePath { get; set; } = @"C:\Program Files\ProfileService\ProfileService.exe";
	public string ToastPath { get; set; } = @"C:\Program Files\ProfileService\LaikoLimitas.exe";
	public string ServiceVersion { get; set; } = "v1";
	public string ToastVersion { get; set; } = "v1";
	public string ClientBuildCode { get; set; } = "";
	public List<string> IgnoreUsers { get; set; } = ["Administrator"];
	public int WorkerWait { get; set; } = 10;
	public int ConfigReload { get; set; } = 60;
	public bool AutoUpdate { get; set; } = true;
	public int UpdateCheck { get; set; } = 300;
	public int LockDelay { get; set; } = 30;
	public int LockUnlock { get; set; } = 60;
	public int LogoutDelay { get; set; } = 15;
	public Dictionary<string, UserConfig> Users { get; set; } = new(StringComparer.OrdinalIgnoreCase);

	public ClientConfig CloneWithoutSecret()
	{
		var copy = (ClientConfig)MemberwiseClone();
		copy.ServerSecret = null!;
		return copy;
	}

	public bool IsIgnoredUser(string username)
	{
		foreach (var ignored in IgnoreUsers)
		{
			if (string.Equals(ignored, username, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}
		return false;
	}
}

public class UserConfig
{
	public string? Title { get; set; }
	public Day Mon { get; set; } = new();
	public Day Tue { get; set; } = new();
	public Day Wed { get; set; } = new();
	public Day Thu { get; set; } = new();
	public Day Fri { get; set; } = new();
	public Day Sat { get; set; } = new();
	public Day Sun { get; set; } = new();

	public Day GetDay(DayOfWeek? dayOfWeek = null) => (dayOfWeek ?? DateTime.Now.DayOfWeek) switch
	{
		DayOfWeek.Monday => Mon,
		DayOfWeek.Tuesday => Tue,
		DayOfWeek.Wednesday => Wed,
		DayOfWeek.Thursday => Thu,
		DayOfWeek.Friday => Fri,
		DayOfWeek.Saturday => Sat,
		DayOfWeek.Sunday => Sun,
		_ => Mon,
	};
}

public class Day
{
	public TimeOnly Start { get; set; } = new(8, 0);
	public TimeOnly End { get; set; } = new(21, 0);
	public int Time { get; set; } = 60;

	public Day() { }

	public Day(string start, string end, int time)
	{
		Start = TimeOnly.Parse(start, CultureInfo.InvariantCulture);
		End = TimeOnly.Parse(end, CultureInfo.InvariantCulture);
		Time = time;
	}
}

public class BuildArtifactFile
{
	public string Id { get; set; } = "";
	public string FileName { get; set; } = "";
	public string Version { get; set; } = "";
	public string BuildCode { get; set; } = "";
	public long Size { get; set; }
	public string Sha256 { get; set; } = "";
}

public class BuildManifest
{
	public string ServerVersion { get; set; } = "";
	public string ServerBuildCode { get; set; } = "";
	public string ClientVersion { get; set; } = "";
	public string ClientBuildCode { get; set; } = "";
	public string ServiceVersion { get; set; } = "";
	public string ServiceBuildCode { get; set; } = "";
	public string ToastVersion { get; set; } = "";
	public string ToastBuildCode { get; set; } = "";
	public List<BuildArtifactFile> Files { get; set; } = [];
}

public static class FileStorage
{
	public static void AtomicWriteAllText(string path, string content)
	{
		string dir = Path.GetDirectoryName(path) ?? AppContext.BaseDirectory;
		Directory.CreateDirectory(dir);
		string tmpPath = $"{path}.{Guid.NewGuid():N}.tmp";
		try
		{
			File.WriteAllText(tmpPath, content);
			File.Move(tmpPath, path, overwrite: true);
		}
		catch
		{
			try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
			throw;
		}
	}
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ClientConfig))]
[JsonSerializable(typeof(UserConfig))]
[JsonSerializable(typeof(Dictionary<string, UserConfig>))]
[JsonSerializable(typeof(SessionUsers))]
[JsonSerializable(typeof(Daily))]
[JsonSerializable(typeof(Day))]
[JsonSerializable(typeof(Tick))]
[JsonSerializable(typeof(ToastMessage))]
[JsonSerializable(typeof(BuildManifest))]
[JsonSerializable(typeof(BuildArtifactFile))]
[JsonSerializable(typeof(string))]
public sealed partial class SharedApiJsonContext : JsonSerializerContext { }

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ServerConfig))]
[JsonSerializable(typeof(ClientConfig))]
[JsonSerializable(typeof(SessionUsers))]
[JsonSerializable(typeof(BuildManifest))]
public sealed partial class SharedFileJsonContext : JsonSerializerContext { }
