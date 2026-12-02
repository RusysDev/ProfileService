using ProfileService;

Directory.SetCurrentDirectory(AppContext.BaseDirectory);

if (args.Length > 0 && args[0].Equals("users", StringComparison.OrdinalIgnoreCase)) {
	Console.WriteLine("\nActive users:");
	foreach (var i in SessionManager.GetAll()) {
		Console.WriteLine($"\t{i.Id}: {i.Name} / {i.State} / {i.Station}");
	}
	return;
}

// Re-enable configured accounts on startup in case a previous reboot left an account disabled
foreach (var i in Config.Data.Users) {
	SessionManager.EnableUser(i.Key);
}

Environment.SetEnvironmentVariable("DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE", "false");
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(); // Required for Windows Service control signals
builder.Services.AddHostedService<ProfileWorkerService>();

var host = builder.Build();
host.Run();
