using System.Net.Http.Json;
using System.Text.Json;

namespace ProfileService;

public static class Sessions {
	private static string LastSessHash = string.Empty; 
	public static SessionUsers Users { get; set; } = Get();
	public static bool WebConn { get; set; }
	public static DateTime LastLoad { get; set; }

	public static SessionUsers Get() {
		try {
			var res = Config.HClient.GetStringAsync("/api/sessionzz").GetAwaiter().GetResult();
			var newHash = Config.GetHash(res);

			if (newHash != LastSessHash) {
				var ret = JsonSerializer.Deserialize<SessionUsers>(res, Config.JsonOpts);
				if (ret != null) {
					WebConn = true;
					Users = ret; LastLoad = DateTime.Now; LastSessHash = newHash;
					ret.Save(); ret.Date = LastLoad.ToString("yyyy-MM-dd");
					return Users = ret;
				}
			}
		}
		catch { Users = GetFromFile(DateTime.Now.ToString("yyyy-MM-dd")); }
		return Users ?? [];
	}


	public static SessionUsers GetFromFile(string date) {
		var f = Path.Combine(AppContext.BaseDirectory, "log", $"{date}.json");
		SessionUsers? ret = null;
		if (File.Exists(f)) {
			try { ret = JsonSerializer.Deserialize<SessionUsers>(File.ReadAllText(f)); }
			catch { }
		}
		ret ??= []; ret.Date = date;
		return ret;
	}

	public static SessionUsers Send(this Tick tick) {
		using var rsp = Config.HClient.PostAsJsonAsync("/api/tick", tick).GetAwaiter().GetResult();
		return (rsp.IsSuccessStatusCode ? rsp.Content.ReadFromJsonAsync<SessionUsers>().GetAwaiter().GetResult() : Users) ?? Users;
	}

	public static void Save(this SessionUsers sess) {
		var f = Path.Combine(AppContext.BaseDirectory, "log", $"{sess.Date}.json");
		File.WriteAllText(f, JsonSerializer.Serialize(sess, Config.JsonOpts));
	}
}

public static class Config {
	public static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
	private static readonly string _cfg = "config.json";
	public static ClientConfig Data { get; set; } = new();
	public static bool WebConn { get; set; }
	public static DateTime LastLoad { get; set; }
	public static string CfgFile { get; set; }

	public static HttpClient HClient { get; set; }


	public static HttpClient GetClient {
		get {
			var ret = new HttpClient() { BaseAddress = new(Data.ServerHost), Timeout=TimeSpan.FromSeconds(2) };
			ret.DefaultRequestHeaders.Add("X-API-Key", Data.ServerSecret);
			return ret;
		}
	}

	static Config() {
		Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "log"));
		CfgFile = Path.Combine(AppContext.BaseDirectory, _cfg);
		ClientConfig? ret = null;
		if (File.Exists(CfgFile)) {
			try { ret = JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(CfgFile)); }
			catch { throw; }
		}
		Data = ret ?? new();
		HClient = GetClient;
		Reload();
	}


	private static string LastConfigHash = string.Empty;
	public static string GetHash(string data) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(data)));

	public static void Reload() {
		try {
			var res = HClient.GetStringAsync("/api/config").GetAwaiter().GetResult();
			var newHash = GetHash(res);

			if (newHash != LastConfigHash) {
				var ret = JsonSerializer.Deserialize<ClientConfig>(res, JsonOpts);
				if (ret != null) {
					if (ret.ServerSecret == Data.ServerSecret && ret.ServerHost == Data.ServerHost) { HClient = GetClient; }
					Data = ret; WebConn = true; LastLoad = DateTime.Now; LastConfigHash = newHash;
					File.WriteAllText(CfgFile, JsonSerializer.Serialize(Data, JsonOpts));
				}
			}
		}
		catch (Exception ex) { Console.WriteLine($"Error getting config: {ex.Message}"); }
	}
}
