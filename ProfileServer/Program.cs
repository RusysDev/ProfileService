using ProfileServer;
using ProfileService;
using System.Reflection;

Directory.SetCurrentDirectory(AppContext.BaseDirectory);

var cfg = Config.Data;
var manifest = Downloads.GetManifest();
if (manifest is null)
{
	string fallbackVersion = Assembly.GetExecutingAssembly()
		.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "v1";
	Config.SetBuildVersions(fallbackVersion, fallbackVersion, "");
}

Environment.SetEnvironmentVariable("DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE", "false");
var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddFilter("Default", LogLevel.Information);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(serverOptions =>
{
	serverOptions.ListenAnyIP(cfg.Port);
	serverOptions.Limits.MaxRequestBodySize = 256 * 1024;
});
builder.Services.ConfigureHttpJsonOptions(options =>
{
	options.SerializerOptions.TypeInfoResolverChain.Insert(0, SharedApiJsonContext.Default);
});
builder.Services.AddHostedService<SessionFlushService>();

var app = builder.Build();

app.MapGet("/health", () => Results.Ok("ok"));

app.MapGet("/api/config", (HttpContext ctx) =>
{
	Downloads.GetManifest();
	var client = Config.GetClientSnapshot(out long version);
	return Extensions.JsonWithETag(ctx, $"\"c-{version}\"", () => client);
}).RequireApiKey();

app.MapGet("/api/session", (HttpContext ctx) =>
{
	var snapshot = Sessions.GetIfModified(etag => Extensions.IsNotModified(ctx, etag), out string etag);
	ctx.Response.Headers.ETag = etag;
	ctx.Response.Headers.CacheControl = "no-cache";
	return snapshot is null ? Results.StatusCode(StatusCodes.Status304NotModified) : Results.Ok(snapshot);
}).RequireApiKey();

app.MapPost("/api/tick", (HttpContext ctx, Tick tick) =>
{
	if (string.IsNullOrWhiteSpace(tick.User))
	{
		return Results.BadRequest();
	}
	var updated = Sessions.Tick(tick, out string etag);
	ctx.Response.Headers.ETag = etag;
	return Results.Ok(updated);
}).RequireApiKey();

app.MapGet("/api/version", (HttpContext ctx) => Downloads.GetManifestResult(ctx)).RequireApiKey();
app.MapGet("/api/download/{key}", (HttpContext ctx, string key) => Downloads.GetFileResult(ctx, key)).RequireApiKey();

app.MapGet("/admin/session", () => Results.Ok(Sessions.Get())).RequireBasicAuth();
app.MapGet("/admin/config", () => Results.Ok(Config.GetUsersSnapshot())).RequireBasicAuth();
app.MapPost("/admin/config", (Dictionary<string, UserConfig> users) =>
{
	Config.UpdateUsers(users);
	return Results.Ok();
}).RequireBasicAuth();

app.MapPost("/admin/limits/{user}", (string user, Day limits) =>
{
	if (limits.Time < 0)
	{
		return Results.BadRequest();
	}
	var updated = Sessions.SetLimit(user, limits);
	return updated is null ? Results.NotFound() : Results.Ok(updated);
}).RequireBasicAuth();

app.MapPost("/admin/message/{user}", (string user, ToastMessage msg) =>
{
	if (string.IsNullOrWhiteSpace(msg.Title))
	{
		return Results.BadRequest();
	}
	var updated = Sessions.SetMessage(user, msg);
	return updated is null ? Results.NotFound() : Results.Ok(updated);
}).RequireBasicAuth();

app.MapGet("/admin/manifest", (HttpContext ctx) => Downloads.GetManifestResult(ctx)).RequireBasicAuth();
app.MapGet("/admin/download/{key}", (HttpContext ctx, string key) => Downloads.GetFileResult(ctx, key)).RequireBasicAuth();

app.MapGet("/admin", (HttpContext ctx) => Extensions.GetFile(ctx, "main.html")).RequireBasicAuth();
app.MapGet("/admin/limits", (HttpContext ctx) => Extensions.GetFile(ctx, "main.html")).RequireBasicAuth();
app.MapGet("/admin/message", (HttpContext ctx) => Extensions.GetFile(ctx, "main.html")).RequireBasicAuth();
app.MapGet("/admin/downloads", (HttpContext ctx) => Extensions.GetFile(ctx, "main.html")).RequireBasicAuth();
app.MapGet("/admin/style.css", (HttpContext ctx) => Extensions.GetFile(ctx, "style.css"));
app.MapGet("/admin/script.js", (HttpContext ctx) => Extensions.GetFile(ctx, "script.js"));

app.Run();
