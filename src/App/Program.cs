using App;

var settings = Settings.FromEnvironment(args);
await using var app = Server.Make(settings, Server.Http());
await app.StartAsync();
Console.WriteLine($"The server listens on {settings.Url}");
await app.WaitForShutdownAsync();
