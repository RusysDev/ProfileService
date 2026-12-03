using ProfileService;

if (args.Length > 0 && args[0].Equals("--set-secret", StringComparison.OrdinalIgnoreCase)) {
	Environment.ExitCode = SecretStore.RunSetSecret(args);
	return;
}

if (args.Length > 0 && args[0].Equals("--delete-secret", StringComparison.OrdinalIgnoreCase)) {
	Environment.ExitCode = SecretStore.RunDeleteSecret();
	return;
}

if (args.Length > 0 && args[0].Equals("--verify", StringComparison.OrdinalIgnoreCase)) {
	Environment.ExitCode = await SelfUpdater.RunSelfVerifyAsync(args);
	return;
}

if (args.Length > 0 && args[0].Equals("--apply-update", StringComparison.OrdinalIgnoreCase)) {
	Environment.ExitCode = SelfUpdater.RunApplyUpdate(args);
	return;
}

Directory.SetCurrentDirectory(AppContext.BaseDirectory);

if (args.Length > 0 && args[0].Equals("users", StringComparison.OrdinalIgnoreCase)) {
	Console.WriteLine("\nActive users:");
	foreach (var i in SessionManager.GetAll()) {
		Console.WriteLine($"\t{i.Id}: {i.Name} / {i.State} / {i.Station}");
	}
	return;
}

Environment.SetEnvironmentVariable("DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE", "false");
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(); // Required for Windows Service control signals
builder.Services.AddHostedService<ProfileWorkerService>();

var host = builder.Build();
host.Run();
