using CcCanary.Core.Ipc;
using CcCanary.Core.Password;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace CcCanary.Service;

// The watching service. Runs as a Windows service (SYSTEM) or as a console program.
// Options (for tests and hand checks):
//   --pipe-name <name>          the status pipe (default CcCanary.Status.v1)
//   --admin-pipe-name <name>    the admin pipe, taking the confirmation exe's requests (default CcCanary.Admin.v1)
//   --run-for <seconds>         stop by itself
//   --config-dir <folder>       where the service keeps its files (default: ProgramData\CC Canary). Hand checks must pass a temporary folder.
//   --add-place <folder>        add a guarded place (may be repeated). The screen's "add a place" request comes in a later stage.
//   --inspect-interval <sec>    seconds between inspections (default 600, provisional)
// Provisional: when not run as a service, the pipes use the default ACL (the console user), not the logon-users / administrators-only ACL,
// and the password file is not given the administrators-only access list.
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var opt = ServiceOptions.Parse(args);
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddWindowsService(o => o.ServiceName = "CcCanary");
        builder.Services.AddSingleton(opt);
        builder.Services.AddHostedService<WatchHostedService>();
        using var host = builder.Build();
        if (opt.RunForSeconds is int s)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(s));
            await host.RunAsync(cts.Token);
        }
        else
        {
            await host.RunAsync();
        }
        return 0;
    }
}

public sealed record ServiceOptions(
    string PipeName,
    int? RunForSeconds,
    string ConfigDir,
    IReadOnlyList<string> AddPlaces,
    int InspectIntervalSeconds,
    string? AdminPipe = null)
{
    public string AdminPipeName => AdminPipe ?? AdminProtocol.DefaultPipeName;

    public const int DefaultInspectIntervalSeconds = 600; // provisional (design: every 10 minutes)

    public static ServiceOptions Parse(string[] args)
    {
        var name = IpcProtocol.DefaultPipeName;
        int? runFor = null;
        var config = EngineOptions.DefaultConfigDir;
        var places = new List<string>();
        var interval = DefaultInspectIntervalSeconds;
        string? admin = null;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--pipe-name") name = args[i + 1];
            else if (args[i] == "--run-for" && int.TryParse(args[i + 1], out var s) && s > 0) runFor = s;
            else if (args[i] == "--admin-pipe-name") admin = args[i + 1];
            else if (args[i] == "--config-dir") config = args[i + 1];
            else if (args[i] == "--add-place") places.Add(args[i + 1]);
            else if (args[i] == "--inspect-interval" && int.TryParse(args[i + 1], out var n) && n > 0) interval = n;
        }
        return new ServiceOptions(name, runFor, config, places, interval, admin);
    }
}

// Connects the parts: the engine (places, inspection, watch, state) and the status pipe that reads it.
public sealed class WatchHostedService : IHostedService
{
    private readonly ServiceOptions _opt;
    private WatchEngine? _engine;
    private StatusPipeServer? _server;
    private AdminPipeServer? _admin;
    private EtwAttributionSource? _source;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public WatchHostedService(ServiceOptions opt) => _opt = opt;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var version = typeof(Program).Assembly.GetName().Version?.ToString() ?? "0";
        var asService = WindowsServiceHelpers.IsWindowsService();
        // The history of who touched what (ETW) needs SYSTEM / administrator. A console run by an ordinary user has no source: rings are then not attributed and nobody is frozen.
        _source = EtwAttributionSource.IsPrivileged() ? new EtwAttributionSource() : null;
        var engineOptions = new EngineOptions(_opt.ConfigDir, Source: _source);
        var engine = _engine = new WatchEngine(engineOptions);
        engine.Load();
        foreach (var p in _opt.AddPlaces)
        {
            var r = engine.AddPlace(p, out var refusal);
            if (r == AddPlaceResult.Invalid)
                Console.Error.WriteLine("--add-place: " + (refusal == CcCanary.Core.Places.PlaceRefusal.None ? "not a full folder path" : "refused (" + refusal + ")") + ": " + p);
        }
        var commands = new AdminCommands(new PasswordStore(engineOptions.PasswordFile, adminsOnly: asService), engine);
        var history = new HistoryReader(() => engine.ReadHistory(DateTimeOffset.Now));   // 1.4
        _server = new StatusPipeServer(_opt.PipeName, () => commands.WithPasswordState(engine.BuildStatus(version, DateTimeOffset.Now)),
            restrictToLogonUsers: asService, history: history.AnswerAsync);
        _server.Start();
        // The admin pipe takes the confirmation exe's requests (end / unfreeze / set the password). The service checks the password; as a service the pipe is for administrators and SYSTEM only.
        _admin = new AdminPipeServer(_opt.AdminPipeName, commands.Handle, adminsOnly: asService);
        _admin.Start();
        _cts = new CancellationTokenSource();
        _loop = engine.RunAsync(TimeSpan.FromSeconds(_opt.InspectIntervalSeconds), _cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _cts?.Cancel();
        if (_loop != null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(15), CancellationToken.None); }
            catch (Exception e) when (e is TimeoutException or OperationCanceledException) { }
        }
        if (_server != null) await _server.DisposeAsync();
        if (_admin != null) await _admin.DisposeAsync();
        _engine?.Dispose();
        _source?.Dispose();
        _cts?.Dispose();
    }
}
