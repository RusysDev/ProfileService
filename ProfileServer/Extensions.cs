using Microsoft.AspNetCore.StaticFiles;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace ProfileServer;

public static class Extensions {
	private static readonly FileExtensionContentTypeProvider ContentTypes = new();
	private static readonly ConcurrentDictionary<string, CachedAsset> AssetCache = new(StringComparer.OrdinalIgnoreCase);
	private static readonly string HtmlDir = Path.Combine(AppContext.BaseDirectory, "html");

	private sealed record CachedAsset(byte[] Content, string ContentType, string ETag, DateTime LastWriteUtc);

	public static RouteHandlerBuilder RequireApiKey(this RouteHandlerBuilder endpoint) =>
		endpoint.AddEndpointFilter(async (context, next) => {
			var httpContext = context.HttpContext;
			string expectedSecret = Config.GetServerSecret();
			if (string.IsNullOrEmpty(expectedSecret) ||
				!httpContext.Request.Headers.TryGetValue("x-api-key", out var extractedKey) ||
				!FixedTimeEquals(extractedKey.ToString(), expectedSecret)) {
				return Results.Unauthorized();
			}
			return await next(context);
		});

	public static RouteHandlerBuilder RequireBasicAuth(this RouteHandlerBuilder endpoint) =>
		endpoint.AddEndpointFilter(async (context, next) => {
			var httpContext = context.HttpContext;
			if (httpContext.Request.Headers.TryGetValue("Authorization", out var authHeader)) {
				string headerValue = authHeader.ToString();
				if (headerValue.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) {
					try {
						var token = headerValue["Basic ".Length..].Trim();
						var credentialBytes = Convert.FromBase64String(token);
						var credentials = Encoding.UTF8.GetString(credentialBytes).Split(':', 2);
						var (expectedUser, expectedPass) = Config.GetAdminCredentials();

						if (credentials.Length == 2 &&
							(FixedTimeEquals(credentials[0], expectedUser) & FixedTimeEquals(credentials[1], expectedPass))) {
							return await next(context);
						}
					}
					catch {
						// Malformed base64 or encoding issues
					}
				}
			}

			httpContext.Response.Headers.WWWAuthenticate = "Basic realm=\"ProfileServer\", charset=\"UTF-8\"";
			return Results.Unauthorized();
		});

	public static IResult GetFile(HttpContext httpContext, string fileName) {
		if (string.IsNullOrEmpty(fileName) || Path.GetFileName(fileName) != fileName) {
			return Results.NotFound();
		}

		string filePath = Path.Combine(HtmlDir, fileName);
		if (!File.Exists(filePath)) {
			AssetCache.TryRemove(fileName, out _);
			return Results.NotFound();
		}

		DateTime lastWriteUtc = File.GetLastWriteTimeUtc(filePath);
		if (!AssetCache.TryGetValue(fileName, out var asset) || asset.LastWriteUtc != lastWriteUtc) {
			byte[] bytes = File.ReadAllBytes(filePath);
			if (!ContentTypes.TryGetContentType(fileName, out var contentType)) {
				contentType = "application/octet-stream";
			}
			string etag = $"\"{Convert.ToHexString(SHA256.HashData(bytes).AsSpan(0, 16))}\"";
			asset = new CachedAsset(bytes, contentType, etag, lastWriteUtc);
			AssetCache[fileName] = asset;
		}

		httpContext.Response.Headers.ETag = asset.ETag;
		httpContext.Response.Headers.CacheControl = "no-cache";

		if (IsNotModified(httpContext, asset.ETag)) {
			return Results.StatusCode(StatusCodes.Status304NotModified);
		}

		return Results.Bytes(asset.Content, asset.ContentType);
	}

	public static IResult JsonWithETag<T>(HttpContext httpContext, string etag, Func<T> payloadFactory) {
		httpContext.Response.Headers.ETag = etag;
		httpContext.Response.Headers.CacheControl = "no-cache";

		if (IsNotModified(httpContext, etag)) {
			return Results.StatusCode(StatusCodes.Status304NotModified);
		}

		return Results.Ok(payloadFactory());
	}

	public static bool IsNotModified(HttpContext httpContext, string etag) {
		if (!httpContext.Request.Headers.TryGetValue("If-None-Match", out var inm)) {
			return false;
		}

		foreach (var raw in inm) {
			if (string.IsNullOrEmpty(raw)) continue;
			foreach (var part in raw.Split(',')) {
				var trimmed = part.AsSpan().Trim();
				if (trimmed.StartsWith("W/".AsSpan(), StringComparison.Ordinal)) {
					trimmed = trimmed[2..];
				}
				if (trimmed.Equals(etag.AsSpan(), StringComparison.Ordinal)) {
					return true;
				}
			}
		}
		return false;
	}

	private static bool FixedTimeEquals(string? left, string? right) {
		if (left is null || right is null) return false;
		Span<byte> leftHash = stackalloc byte[32];
		Span<byte> rightHash = stackalloc byte[32];
		SHA256.HashData(Encoding.UTF8.GetBytes(left), leftHash);
		SHA256.HashData(Encoding.UTF8.GetBytes(right), rightHash);
		return CryptographicOperations.FixedTimeEquals(leftHash, rightHash);
	}
}
