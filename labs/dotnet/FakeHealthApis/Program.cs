// Console runner for the fake health systems: dotnet run --project labs/dotnet/FakeHealthApis [-- --url ... --quiet]
// Defaults come from FAKE_API_URL and FAKE_API_KEY. Run it in a second terminal to show the request log to a class.
using FakeHealthApis;

var url = Environment.GetEnvironmentVariable("FAKE_API_URL");
if (string.IsNullOrWhiteSpace(url)) url = "http://127.0.0.1:5080";
var apiKey = Environment.GetEnvironmentVariable("FAKE_API_KEY");
var quiet = false;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--url" when i + 1 < args.Length: url = args[++i]; break;
        case "--quiet": quiet = true; break;
        default:
            Console.Error.WriteLine("Usage: FakeHealthApis [--url http://127.0.0.1:5080] [--quiet]");
            return 2;
    }
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

await using var host = await FakeApiHost.StartAsync(url, quiet, apiKey);

if (!quiet)
{
    Console.WriteLine($"Fake Health APIs listening on {host.Url}");
    Console.WriteLine("Synthetic data, fake systems. Nothing here is real.");
    Console.WriteLine("Systems: ehr, lis, pharmacy, docs, knowledge, translate, consent");
    Console.WriteLine($"Scripted model: {host.Url}/v1   Request log: {host.Url}/admin/requests");
    Console.WriteLine("Press Ctrl+C to stop.");
    Console.WriteLine();
}

await host.WaitForShutdownAsync(stop.Token);
return 0;
