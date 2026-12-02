using ProfileService;

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => {
	e.Cancel = true;
	cts.Cancel();
};

var Print = (string text) => Console.WriteLine($"{text}\x1b[K");
int incr = 0;

Console.Clear();
try {
	while (!cts.IsCancellationRequested) {
		incr++;

		await Config.ReloadAsync(cts.Token);
		var sess = SessionManager.GetAll();
		var data = await Sessions.GetAsync(cts.Token);

		Console.SetCursorPosition(0, 0);

		Print($"Run: {incr}");
		Print("Config: ");
		Print($"     {Config.Data.ServerHost} ({Config.CfgFile})");
		Print($"     {Config.LastLoad:HH:mm:ss} {(Config.WebConn ? "(Online)  " : "(Offline) ")}");
		Print("");
		Print("Logins:");
		foreach (var i in sess) {
			var line = Console.CursorTop;
			Console.Write($"     {i.Id}");
			Console.SetCursorPosition(8, line);
			Console.Write(i.Name);
			Console.SetCursorPosition(25, line);
			Print($" {i.State} {i.Station}");
		}
		Print("");
		Print("Sessions: ");
		foreach (var i in data) {
			var line = Console.CursorTop;
			Console.Write($"     {i.Key}");
			Console.SetCursorPosition(25, line);
			Print($" {i.Value.Remain / 60}/{i.Value.Limit / 60} {(i.Value.Locked ? "Locked" : "Unlocked")} ({i.Value.Start}-{i.Value.End}/{i.Value.Time})");

			SessionManager.DisableUser(i.Key, i.Value.Locked);
		}
		Console.Write("\x1b[J");

		await Task.Delay(TimeSpan.FromSeconds(5), cts.Token);
	}
}
catch (OperationCanceledException) { }
finally {
	SessionManager.CancelAll();
}
