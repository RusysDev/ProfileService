
using ProfileService;
using System.Text.Json;
using System.Text.Json.Serialization;

var cfg = Config.Data;

var usr = SessionManager.GetActive();


var Print = (string text) => { Console.WriteLine($"{text}\x1b[K"); };

var incr = 0;

var opts = new JsonSerializerOptions() { WriteIndented = true };

while (true) {
	incr++;

	Config.Reload();
	var sess = SessionManager.GetAll();
	var data = Sessions.Get();


	Console.Clear();
	Console.SetCursorPosition(0, 0);


	Print($"Run: {incr}");
	Print($"Config: ");
	Print($"     {Config.Data.ServerHost} ({Config.CfgFile})");
	Print($"     {Config.LastLoad:HH:mm:ss} {(Config.WebConn?"(Online)  ":"(Offline) ")}");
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
		Print($" {i.Value.Remain/60}/{i.Value.Limit/60} {(i.Value.Locked ? "Locked" : "Unlocked")} ({i.Value.Start}-{i.Value.End}/{i.Value.Time})");

		SessionManager.DisableUser(i.Key, i.Value.Locked);
	}


	Thread.Sleep(5000);
}

