using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ProfileService;

public static class Sessions {
	private static readonly object _lock = new();
	private static readonly string _logDir = Path.Combine(AppContext.BaseDirectory, "log");
	private static EntityTagHeaderValue? _lastSessionETag;
	private static string _lastSessHash = string.Empty;

	public static SessionUsers Users { get; set; } = Get();
	public static bool WebConn { get; set; }
	public static DateTime LastLoad { get; set; }

	public static SessionUsers Get() => GetAsync().GetAwaiter().GetResult();

	public static async Task<SessionUsers> GetAsync(CancellationToken ct = default) {
		string today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
		try {
			using var req = new HttpRequestMessage(HttpMethod.Get, "/api/session");
			EntityTagHeaderValue? etag;
			lock (_lock) etag = _lastSessionETag;
			if (etag is not null) {
				req.Headers.IfNoneMatch.Add(etag);
			}

			using var rsp = await Config.HClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
			if (rsp.StatusCode == HttpStatusCode.NotModified) {
				lock (_lock) {
					WebConn = true;
					LastLoad = DateTime.Now;
					if (Users is { Count: > 0 } && Users.Date == today) {
						return Users;
					}
				}
			}
			else if (rsp.IsSuccessStatusCode) {
				string res = await rsp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
				EntityTagHeaderValue? newETag = rsp.Headers.ETag;
				string newHash = Config.GetHash(res);

				bool changed;
				lock (_lock) {
					WebConn = true;
					LastLoad = DateTime.Now;
					if (newETag is not null) {
						_lastSessionETag = newETag;
					}
					changed = newHash != _lastSessHash || Users is null || Users.Date != today;
				}

				if (changed) {
					var ret = JsonSerializer.Deserialize(res, SharedApiJsonContext.Default.SessionUsers);
					if (ret is not null) {
						ret.Date = today;
						lock (_lock) {
							Users = ret;
							_lastSessHash = newHash;
						}
						ret.Save();
						return ret;
					}
				}

				lock (_lock) {
					return Users ?? [];
				}
			}
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested) {
			throw;
		}
		catch {
			WebConn = false;
			lock (_lock) {
				if (Users is { Count: > 0 } && Users.Date == today) {
					return Users;
				}
			}
			var loaded = GetFromFile(today);
			lock (_lock) {
				Users = loaded;
				return loaded;
			}
		}

		lock (_lock) {
			return Users ?? [];
		}
	}

	public static SessionUsers GetFromFile(string date) =>
		SessionUsers.LoadFromFile(Path.Combine(_logDir, $"{date}.json"), date);

	public static SessionUsers Send(this Tick tick) => SendAsync(tick).GetAwaiter().GetResult();

	public static async Task<SessionUsers> SendAsync(this Tick tick, CancellationToken ct = default) {
		try {
			using var rsp = await Config.HClient
				.PostAsJsonAsync("/api/tick", tick, SharedApiJsonContext.Default.Tick, ct)
				.ConfigureAwait(false);

			if (rsp.IsSuccessStatusCode) {
				var updated = await rsp.Content
					.ReadFromJsonAsync(SharedApiJsonContext.Default.SessionUsers, ct)
					.ConfigureAwait(false);

				if (updated is not null) {
					updated.Date = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
					lock (_lock) {
						WebConn = true;
						LastLoad = DateTime.Now;
						Users = updated;
						_lastSessionETag = rsp.Headers.ETag;
					}
					return updated;
				}
			}
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested) {
			throw;
		}
		catch {
			WebConn = false;
		}

		lock (_lock) {
			return Users ?? [];
		}
	}

	public static void Save(this SessionUsers sess) {
		string path = Path.Combine(_logDir, $"{sess.Date}.json");
		string json = JsonSerializer.Serialize(sess, SharedFileJsonContext.Default.SessionUsers);
		FileStorage.AtomicWriteAllText(path, json);
	}
}

public static class Config {
	private static readonly object _lock = new();
	private static readonly string _cfg = "config.json";
	private static EntityTagHeaderValue? _lastConfigETag;
	private static string _lastConfigHash = string.Empty;
	private static bool _usingSecretStore;

	public static ClientConfig Data { get; set; } = new();
	public static bool WebConn { get; set; }
	public static DateTime LastLoad { get; set; }
	public static string CfgFile { get; set; }
	public static HttpClient HClient { get; set; }

	public static HttpClient GetClient {
		get {
			var handler = new SocketsHttpHandler {
				PooledConnectionLifetime = TimeSpan.FromMinutes(5)
			};
			var ret = new HttpClient(handler) {
				BaseAddress = new Uri(Data.ServerHost),
				Timeout = TimeSpan.FromSeconds(2)
			};
			if (!string.IsNullOrEmpty(Data.ServerSecret)) {
				ret.DefaultRequestHeaders.Add("X-API-Key", Data.ServerSecret);
			}
			return ret;
		}
	}

	static Config() {
		Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "log"));
		CfgFile = Path.Combine(AppContext.BaseDirectory, _cfg);
		ClientConfig? loaded = null;
		if (File.Exists(CfgFile)) {
			try {
				loaded = JsonSerializer.Deserialize(File.ReadAllText(CfgFile), SharedFileJsonContext.Default.ClientConfig);
			}
			catch { }
		}

		bool fileHadSecret = !string.IsNullOrWhiteSpace(loaded?.ServerSecret);
		Data = Normalize(loaded ?? new ClientConfig());

		if (SecretStore.IsSupported) {
			string? storedSecret = SecretStore.TryGet();
			if (!string.IsNullOrWhiteSpace(storedSecret)) {
				Data.ServerSecret = storedSecret;
				_usingSecretStore = true;
				if (fileHadSecret) {
					TrySaveConfigFile(Data);
				}
			}
			else if (fileHadSecret && SecretStore.TrySet(Data.ServerSecret)) {
				_usingSecretStore = true;
				TrySaveConfigFile(Data);
			}
		}

		HClient = GetClient;
		Reload();
	}

	public static string GetHash(string data) =>
		Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data)));

	public static void Reload() => ReloadAsync().GetAwaiter().GetResult();

	public static async Task ReloadAsync(CancellationToken ct = default) {
		try {
			using var req = new HttpRequestMessage(HttpMethod.Get, "/api/config");
			EntityTagHeaderValue? etag;
			lock (_lock) etag = _lastConfigETag;
			if (etag is not null) {
				req.Headers.IfNoneMatch.Add(etag);
			}

			using var rsp = await HClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
			if (rsp.StatusCode == HttpStatusCode.NotModified) {
				lock (_lock) {
					WebConn = true;
					LastLoad = DateTime.Now;
				}
				return;
			}

			rsp.EnsureSuccessStatusCode();
			string res = await rsp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
			EntityTagHeaderValue? newETag = rsp.Headers.ETag;
			string newHash = GetHash(res);

			bool changed;
			lock (_lock) {
				WebConn = true;
				LastLoad = DateTime.Now;
				if (newETag is not null) {
					_lastConfigETag = newETag;
				}
				changed = newHash != _lastConfigHash;
			}

			if (changed) {
				var ret = JsonSerializer.Deserialize(res, SharedApiJsonContext.Default.ClientConfig);
				if (ret is not null) {
					ret = Normalize(ret);
					string? secretToPersist = null;
					string saveJson;
					lock (_lock) {
						if (string.IsNullOrWhiteSpace(ret.ServerSecret)) {
							ret.ServerSecret = Data.ServerSecret;
						}
						bool secretChanged = !string.Equals(ret.ServerSecret, Data.ServerSecret, StringComparison.Ordinal);
						bool endpointChanged = secretChanged || !string.Equals(ret.ServerHost, Data.ServerHost, StringComparison.Ordinal);
						if (SecretStore.IsSupported && !string.IsNullOrWhiteSpace(ret.ServerSecret) && (secretChanged || !_usingSecretStore)) {
							secretToPersist = ret.ServerSecret;
						}
						Data = ret;
						_lastConfigHash = newHash;
						if (endpointChanged) {
							HClient = GetClient;
							_lastConfigETag = null;
						}
					}

					if (secretToPersist is not null && SecretStore.TrySet(secretToPersist)) {
						lock (_lock) _usingSecretStore = true;
					}

					lock (_lock) {
						saveJson = SerializeForDiskLocked(Data);
					}
					FileStorage.AtomicWriteAllText(CfgFile, saveJson);
				}
			}
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested) {
			throw;
		}
		catch {
			WebConn = false;
		}
	}

	private static string SerializeForDiskLocked(ClientConfig cfg) =>
		JsonSerializer.Serialize(
			_usingSecretStore ? cfg.CloneWithoutSecret() : cfg,
			SharedFileJsonContext.Default.ClientConfig);

	private static void TrySaveConfigFile(ClientConfig cfg) {
		try {
			string json;
			lock (_lock) json = SerializeForDiskLocked(cfg);
			FileStorage.AtomicWriteAllText(CfgFile, json);
		}
		catch { }
	}

	private static ClientConfig Normalize(ClientConfig cfg) {
		cfg.ServerSecret ??= "";
		cfg.Users = new Dictionary<string, UserConfig>(cfg.Users, StringComparer.OrdinalIgnoreCase);
		return cfg;
	}
}
