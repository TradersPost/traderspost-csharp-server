// The entry: it reads the settings and starts the server. The app itself is in MyApp.cs.
using App;

var settings = Settings.FromEnvironment(args);
try
{
    await using var store = settings.Database is { } database ? await PostgresStore.OpenAsync(database) : null;
    await using var app = MyApp.Make(settings, store);
    await app.StartAsync();
    Console.WriteLine($"The server listens on {settings.Url}");

    // When it is told to stop, the calls that are under way get their answer first. Your own code stops too, so that another process can go on with it at once.
    await app.WaitForShutdownAsync();

    return 0;
}
catch (Exception why) when (why is ArgumentException or IOException or Npgsql.NpgsqlException)
{
    Console.Error.WriteLine($"The server stopped: {why.Message}");

    return 1;
}
