using System.IO.Pipes;
using System.Security.Principal;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Tray;

namespace CcCanary.Core.Tests.Ipc;

// 1.3.1, the mouth of the service: who made the pipe, how long one reader may hold a place, and how large an answer may be.
// Every pipe here has a name of its own; the product's pipes are never opened.
[Collection("PipeTiming")]
public class PipeGuardTests
{
    private static string Untrusted() => "CcCanaryUntrusted." + Guid.NewGuid().ToString("N");
    private static string Own() => "CcCanaryTest." + Guid.NewGuid().ToString("N");
    private static SecurityIdentifier Sid(WellKnownSidType t) => new(t, null);

    private static StatusResponse Response(IReadOnlyList<StoppedParty>? stopped = null) =>
        new(OverallState.S5Alert, ServiceCondition.Alert, TrayIcon.Alert, [new PlaceStatus("C:\\x", PlaceState.P6RangCleaning)], "t",
            new DateTimeOffset(2026, 12, 9, 1, 2, 3, TimeSpan.Zero), stopped, "Multiple");

    // ---- the owner of the pipe ----

    // A pipe made the way any unprivileged program can make one: the client must go away without one byte.
    private static async Task<(T Result, int Received)> AgainstFake<T>(Func<string, Task<T>> client)
    {
        string name = Untrusted();
        await using var fake = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var owner = (SecurityIdentifier)fake.GetAccessControl().GetOwner(typeof(SecurityIdentifier))!;
        Assert.False(PipeOwner.IsService(owner), "this test needs a run without elevation (the pipe it makes is owned by " + owner + ")");
        var connected = fake.WaitForConnectionAsync();   // waiting before the client starts: it goes away at once
        var received = Task.Run(async () =>
        {
            await connected;
            var buf = new byte[4096];
            int total = 0, n;
            using var limit = new CancellationTokenSource(10000);
            while ((n = await fake.ReadAsync(buf, limit.Token)) > 0) total += n;
            return total;
        });
        var result = await client(name);
        return (result, await received);
    }

    [Fact]
    public async Task The_admin_client_sends_nothing_to_a_pipe_an_ordinary_process_made()
    {
        var (call, received) = await AgainstFake(name => AdminPipeClient.SendAsync(name, new AdminRequest(AdminProtocol.TerminateKind, "pw-for-test"), TimeSpan.FromSeconds(3)));
        Assert.Equal(0, received);
        Assert.Equal(AdminCallKind.Untrusted, call.Kind);
        Assert.Null(call.Response);
    }

    [Fact]
    public async Task The_status_client_sends_nothing_to_a_pipe_an_ordinary_process_made_and_calls_it_not_connected()
    {
        var (read, received) = await AgainstFake(name => StatusPipeClient.ReadStatusAsync(name, TimeSpan.FromSeconds(3)));
        Assert.Equal(0, received);
        Assert.Equal(StatusReadKind.NotConnected, read.Kind);
        Assert.Null(read.Response);
    }

    [Theory]
    [InlineData(WellKnownSidType.LocalSystemSid, true)]
    [InlineData(WellKnownSidType.BuiltinAdministratorsSid, true)]
    [InlineData(WellKnownSidType.BuiltinUsersSid, false)]
    [InlineData(WellKnownSidType.LocalServiceSid, false)]
    [InlineData(WellKnownSidType.NetworkServiceSid, false)]
    [InlineData(WellKnownSidType.AuthenticatedUserSid, false)]
    [InlineData(WellKnownSidType.WorldSid, false)]
    public void Only_system_and_administrators_count_as_the_service(WellKnownSidType owner, bool expected) => Assert.Equal(expected, PipeOwner.IsService(Sid(owner)));

    [Fact]
    public void An_ordinary_account_and_an_unread_owner_are_not_the_service_and_the_own_account_never_counts_for_the_product_names()
    {
        var user = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
        Assert.False(PipeOwner.IsService(user));
        Assert.False(PipeOwner.IsService(null));
        Assert.False(PipeOwner.Trusts(Own(), null, null));
        Assert.True(PipeOwner.Trusts(Own(), user, user));                 // the seam of these tests
        Assert.False(PipeOwner.Trusts(Own(), new SecurityIdentifier("S-1-5-21-1-2-3-1002"), user));
        Assert.False(PipeOwner.Trusts(Untrusted(), user, user));
        foreach (var name in new[] { IpcProtocol.DefaultPipeName, AdminProtocol.DefaultPipeName, AdminProtocol.DefaultPipeName.ToUpperInvariant() })
        {
            Assert.False(PipeOwner.Trusts(name, user, user), name);
            Assert.True(PipeOwner.Trusts(name, Sid(WellKnownSidType.LocalSystemSid), user), name);
        }
    }

    // The ordinary user's tray must be able to read the owner of the service's status pipe: it is granted ReadWrite there.
    [Fact]
    public void The_right_given_to_logged_on_users_includes_reading_the_owner() =>
        Assert.Equal(PipeAccessRights.ReadPermissions, PipeAccessRights.ReadWrite & PipeAccessRights.ReadPermissions);

    // ---- a reader that does not read ----

    [Theory]
    [InlineData(false)]   // never reads the answer
    [InlineData(true)]    // reads all of it and never closes
    public async Task Sixteen_readers_that_never_read_or_never_close_hold_their_places_only_for_the_limit(bool reads)
    {
        string name = Own();
        int asked = 0;
        await using var server = new StatusPipeServer(name, () => { Interlocked.Increment(ref asked); return Response(); }, false, TimeSpan.FromSeconds(3));
        server.Start();
        for (int round = 1; round <= 2; round++)
        {
            var idle = new List<NamedPipeClientStream>();
            try
            {
                int before = Volatile.Read(ref asked);
                var held = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; i < 16; i++)
                {
                    var c = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                    idle.Add(c);
                    await c.ConnectAsync(5000);
                    await IpcCodec.WriteAsync(c, new StatusRequest(IpcProtocol.ReadStatusKind), CancellationToken.None);
                    if (reads) await IpcCodec.ReadAsync<StatusResponse>(c, CancellationToken.None);
                }
                Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref asked) >= before + 16, 2000), "the sixteen were not all taken: " + asked);
                var extra = await StatusPipeClient.ReadStatusAsync(name, TimeSpan.FromMilliseconds(500));
                if (held.Elapsed < TimeSpan.FromSeconds(3))   // only while none of the sixteen can have reached its limit (a loaded machine may be later)
                    Assert.False(extra.IsOk, "all places are taken, yet one more was answered");

                var clock = System.Diagnostics.Stopwatch.StartNew();
                StatusReadResult read;
                do
                {
                    await Task.Delay(200);
                    read = await StatusPipeClient.ReadStatusAsync(name, TimeSpan.FromSeconds(1));
                } while (!read.IsOk && clock.Elapsed < TimeSpan.FromSeconds(10));
                Assert.True(read.IsOk, "round " + round + ": the places were never given back: " + read.Detail);
            }
            finally { foreach (var c in idle) c.Dispose(); }
        }
    }

    // ---- an answer that does not fit ----

    private static StoppedParty Party(int i, bool frozen = true, string? resolution = null, string role = "子孫") =>
        new(new string('長', 120), 1000 + i, new DateTimeOffset(2026, 12, 9, 1, 0, 0, TimeSpan.Zero), role, frozen,
            frozen ? null : string.Join(" / ", Enumerable.Repeat("止めるための組（ジョブ）に入れられませんでした", 40)), resolution);

    private static List<StoppedParty> Thousand() => Enumerable.Range(0, 1000).Select(i =>
        i < 300 ? Party(i, frozen: false, resolution: "終了した")
        : i < 990 ? Party(i)
        : i < 999 ? Party(i, frozen: false)
        : Party(i, role: "登録のエージェント")).ToList();

    private static int Bytes(StatusResponse r) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(r, IpcProtocol.Json).Length;

    [Fact]
    public void A_thousand_rows_are_cut_to_the_limit_with_the_open_ones_first_and_the_whole_counts_kept()
    {
        var full = Response(Thousand());
        Assert.True(Bytes(full) > IpcProtocol.MaxMessageBytes);
        var fit = StatusFit.Fit(full);
        Assert.True(Bytes(fit) <= IpcProtocol.MaxMessageBytes, "too long: " + Bytes(fit));
        Assert.True(Bytes(fit) > IpcProtocol.MaxMessageBytes / 2, "far more was left out than needed: " + Bytes(fit));
        var t = fit.StoppedTotals!;
        Assert.Equal((1000, 700, 691), (t.All, t.Open, t.OpenFrozen));
        Assert.Equal(1000 - fit.Stopped!.Count, t.Omitted);
        Assert.DoesNotContain(fit.Stopped, p => p.IsSettled);
        Assert.Equal(9, fit.Stopped.Count(p => !p.Frozen));              // every one the person has to act on
        Assert.Contains(fit.Stopped, p => p.Role == "登録のエージェント");
        Assert.All(fit.Stopped, p => Assert.True(p.Name.Length <= 81 && (p.Note?.Length ?? 0) <= 600));
        Assert.All(fit.Stopped.Where(p => p.Note is not null), p => Assert.All(NoteWording.Read(p.Note), w => Assert.Equal("止めるための組（ジョブ）に入れられませんでした", w.Reason)));

        var vm = DetectionViewModel.From(DetectionFactsReader.From(fit), TimeZoneInfo.Utc);
        Assert.Contains("700 件中 691 件", vm.StopLine);
        Assert.Contains("1,000 件", vm.OmittedLine);
        Assert.Contains(t.Omitted.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " 件を一覧から省いています", vm.OmittedLine);
    }

    [Fact]
    public void An_answer_that_fits_is_sent_as_it_is_and_says_nothing_about_rows_left_out()
    {
        var full = Response([Party(1), Party(2, frozen: false)]);
        Assert.Same(full, StatusFit.Fit(full));
        Assert.DoesNotContain("StoppedTotals", System.Text.Json.JsonSerializer.Serialize(full, IpcProtocol.Json));
        Assert.Null(DetectionViewModel.From(DetectionFactsReader.From(full), TimeZoneInfo.Utc).OmittedLine);
    }

    [Fact]
    public void With_no_row_left_the_window_still_says_how_many_there_are()
    {
        var full = Response([Party(1), Party(2)]) with { Attribution = null };
        var fit = StatusFit.Fit(full, maxBytes: Bytes(full with { Stopped = [] }) + 120);
        Assert.Empty(fit.Stopped!);
        var vm = DetectionViewModel.From(DetectionFactsReader.From(fit), TimeZoneInfo.Utc);
        Assert.Contains("2 件の全部", vm.StopLine);
        Assert.Contains("2 件を一覧から省いています", vm.OmittedLine);
    }

    [Fact]
    public async Task The_pipe_answers_a_list_that_is_longer_than_the_limit()
    {
        string name = Own();
        await using var server = new StatusPipeServer(name, () => Response(Thousand()), false);
        server.Start();
        var read = await StatusPipeClient.ReadStatusAsync(name, TimeSpan.FromSeconds(10));
        Assert.True(read.IsOk, read.Detail);
        Assert.Equal(1000, read.Response!.StoppedTotals!.All);
    }
}
