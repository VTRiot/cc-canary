using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace CcCanary.Service.Tests;

/// <summary>
/// Two native parts of TraceEvent are not handed out (CcCanary.Service.csproj). The product must not start using what loads them:
/// the "NT Kernel Logger" session, heap records, merging or rewriting .etl files (KernelTraceControl.dll), and symbols (msdia140.dll).
/// </summary>
public class TraceEventPartsTests
{
    private static readonly string[] ForbiddenNames = { "SymbolReader", "SymbolPath", "ETWReloggerTraceEventSource", "KernelSessionName" };
    private static readonly string[] ForbiddenMembers = { "Merge", "MergeInPlace", "EnableWindowsHeapProvider", "get_KernelSessionName" };
    private const string ForbiddenSource = @"NT Kernel Logger|KernelSessionName|SymbolReader|SymbolPath|Relogger|MergeInPlace|TraceEventSession\s*\.\s*Merge\b|WindowsHeapProvider|Dia2Lib|msdia";

    private static string RepoRoot()
    {
        string? d = AppContext.BaseDirectory;
        while (d != null && !File.Exists(Path.Combine(d, "CcCanary.slnx"))) d = Path.GetDirectoryName(d);
        return d ?? throw new InvalidOperationException("CcCanary.slnx not found above " + AppContext.BaseDirectory);
    }

    private static IEnumerable<string> Sources() => Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.cs", SearchOption.AllDirectories)
        .Where(f => !f.Contains(@"\obj\", StringComparison.Ordinal) && !f.Contains(@"\bin\", StringComparison.Ordinal));

    [Fact]
    public void No_source_of_the_product_names_the_ways_that_load_the_parts_left_out()
    {
        var files = Sources().ToList();
        Assert.Contains(files, f => f.EndsWith("EtwAttributionSource.cs", StringComparison.Ordinal));   // the search does look
        var bad = files.Where(f => Regex.IsMatch(File.ReadAllText(f), ForbiddenSource)).Select(Path.GetFileName);
        Assert.Empty(bad);
        foreach (string sample in new[] { "new TraceEventSession(\"NT Kernel Logger\")", "TraceEventSession.Merge(files, \"a.etl\")", "new SymbolReader(log)" })
            Assert.Matches(ForbiddenSource, sample);
    }

    // The compiled service: an alias or "using static" in the source does not hide what is called.
    [Fact]
    public void The_compiled_service_refers_to_none_of_them()
    {
        using var file = File.OpenRead(typeof(EtwAttributionSource).Assembly.Location);
        using var pe = new PEReader(file);
        var md = pe.GetMetadataReader();
        var types = md.TypeReferences.Select(h => md.GetString(md.GetTypeReference(h).Name)).ToList();
        var members = md.MemberReferences.Select(h => md.GetString(md.GetMemberReference(h).Name)).ToList();
        Assert.Contains("TraceEventSession", types);
        Assert.Contains("EnableKernelProvider", members);
        Assert.Empty(types.Intersect(ForbiddenNames));
        Assert.Empty(members.Intersect(ForbiddenMembers));
    }

    // Only the service holds TraceEvent: the checks above look at all of it.
    [Fact]
    public void Only_the_service_project_takes_TraceEvent()
    {
        var with = Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.csproj", SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f).Contains("Include=\"Microsoft.Diagnostics.Tracing.TraceEvent\"", StringComparison.Ordinal))
            .Select(Path.GetFileName);
        Assert.Equal(new[] { "CcCanary.Service.csproj" }, with);
    }
}
