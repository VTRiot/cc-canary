using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;

namespace CcCanary.Core.Tests.Attribution;

/// <summary>Which processes count as an AI agent, and which look like one but do not.</summary>
public class AgentRegistryPlacesTests
{
    private static ProcessRecord Record(string image, string? commandLine = null, string? imagePath = null)
        => new(new ProcessIdentity(1, 1), 0, image, imagePath, commandLine, null);

    private static string? Who(string image, string? commandLine = null, string? imagePath = null)
        => AgentRegistry.Default().Match(Record(image, commandLine, imagePath))?.Name;

    [Theory]
    [InlineData("Codex", @"node C:\x\node_modules\@openai\codex\bin\codex.js")]
    [InlineData("Codex", "node /x/node_modules/@openai/codex/bin/codex.js")]
    [InlineData("Gemini CLI", @"""node"" ""C:\x\npm\node_modules\@google\gemini-cli\dist\index.js""")]
    [InlineData("Gemini CLI", "node /x/node_modules/@google/gemini-cli/dist/index.js")]
    [InlineData("Gemini CLI", @"node C:\x\npm-cache\_npx\1a2b\node_modules\@google\gemini-cli\bundle\gemini.js")]
    [InlineData("GitHub Copilot CLI", @"node C:\x\node_modules\@github\copilot\index.js")]
    [InlineData("GitHub Copilot CLI", "node /x/node_modules/@github/copilot/index.js")]
    [InlineData("Cursor CLI", @"node.exe C:\Users\x\AppData\Local\cursor-agent\versions\1\index.js")]
    [InlineData("Qwen Code", @"node C:\x\node_modules\@qwen-code\qwen-code\cli.js")]
    [InlineData("Qwen Code", "node /x/node_modules/@qwen-code/qwen-code/cli.js")]
    public void Node_is_the_agent_its_command_line_names_with_either_separator(string name, string commandLine)
        => Assert.Equal(name, Who("node.exe", commandLine));

    [Theory]
    [InlineData(@"C:\Users\x\AppData\Local\Microsoft\WinGet\Packages\GitHub.Copilot_Microsoft.Winget.Source_8wekyb3d8bbwe\copilot.exe")]
    [InlineData(@"C:\x\WinGet\Packages\GitHub.Copilot.Prerelease_Microsoft.Winget.Source_8wekyb3d8bbwe\copilot.exe")]
    [InlineData(@"C:\x\node_modules\@github\copilot-win32-x64\copilot.exe")]
    [InlineData("C:/x/node_modules/@github/copilot/copilot.exe")]
    [InlineData(@"C:\Users\x\AppData\Local\GitHubCopilotCLI\copilot.exe")]
    public void Copilot_exe_in_the_places_of_the_command_line_tool_is_the_agent(string path)
        => Assert.Equal("GitHub Copilot CLI", Who("copilot.exe", null, path));

    [Theory]
    [InlineData(null)]   // no place known
    [InlineData(@"C:\Program Files\WindowsApps\Microsoft.Copilot_1.0.0.0_x64__8wekyb3d8bbwe\copilot.exe")]   // Windows' own app
    [InlineData(@"C:\x\.vscode\extensions\github.copilot-chat-0.1\copilot.exe")]
    [InlineData(@"C:\x\node_modules\@github\copilot-helper\copilot.exe")]
    [InlineData(@"C:\x\GitHub.CopilotApp\copilot.exe")]
    public void Copilot_exe_elsewhere_is_not(string? path)
        => Assert.Null(Who("copilot.exe", null, path));

    [Fact]
    public void Cursor_is_found_by_the_place_of_its_node_too_and_OpenCode_by_its_name()
    {
        Assert.Equal("Cursor CLI", Who("node.exe", "node index.js", @"C:\Users\x\AppData\Local\cursor-agent\versions\1\node.exe"));
        Assert.Equal("OpenCode", Who("opencode.exe"));
    }

    [Theory]
    [InlineData("Cursor.exe", @"C:\x\cursor\Cursor.exe --cursor-agent", @"C:\x\cursor-agent\Cursor.exe")]
    [InlineData("node.exe", "node server.js", @"C:\Program Files\nodejs\node.exe")]
    [InlineData("node.exe", null, null)]
    [InlineData("node.exe", @"node C:\x\node_modules\@openai\codex-sdk\index.js", null)]
    [InlineData("node.exe", @"node C:\x\node_modules\@google\gemini-cli-core\index.js", null)]
    [InlineData("node.exe", @"node C:\x\node_modules\@github\copilot-language-server\index.js", null)]
    [InlineData("node.exe", @"node C:\x\node_modules\my@github\copilot\index.js", null)]
    [InlineData("node.exe", @"node C:\x\cursor-agent-notes\server.js", null)]
    [InlineData("node.exe", @"node C:\x\my-cursor-agent\server.js", @"C:\x\old-cursor-agent\node.exe")]
    [InlineData("node.exe", @"node C:\x\node_modules\@qwen-code\qwen-code-core\index.js", null)]
    [InlineData("opencode-helper.exe", null, null)]
    [InlineData("node.exe", @"node C:\x\node_modules\npm\bin\npx-cli.js @google/gemini-cli@latest", null)]   // named as an argument only
    [InlineData("node.exe", @"node C:\x\node_modules\npm\bin\npm-cli.js install -g @openai/codex", null)]
    public void Look_alikes_are_not_agents(string image, string? commandLine, string? path)
        => Assert.Null(Who(image, commandLine, path));

    private const string Winget = @"C:\x\WinGet\Packages\GitHub.Copilot_Microsoft.Winget.Source_8wekyb3d8bbwe\copilot.exe";

    // The event tells a name and a command line; the place of copilot.exe is read from the OS at its birth.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_birth_from_the_event_source_is_matched_by_command_line_and_copilot_by_its_place(bool rundown)
    {
        long now = DateTime.UtcNow.ToFileTimeUtc();
        var asked = new List<int>();
        var mapper = new EtwEventMapper(new AttributionClock(), pid => new ProcessIdentity(pid, now), null, pid => { asked.Add(pid); return pid switch { 11 => Winget, 12 => @"C:\Program Files\WindowsApps\Microsoft.Copilot_1\Copilot.exe", 13 => @"C:\x\cursor-agent\versions\1\node.exe", _ => @"C:\Program Files\nodejs\node.exe" }; });
        var table = new ProcessTable();
        string? Name(int pid, string image, string? commandLine)
        {
            var b = mapper.Birth(pid, 1, image, commandLine, DateTime.FromFileTimeUtc(now), 0, rundown)!;   // the birth's own time: DateTime.Now drifts past the 50 ms tolerance on a busy machine
            table.Add(b);
            return AgentRegistry.Default().Match(table.Find(b.Identity)!)?.Name;
        }
        Assert.Equal("Gemini CLI", Name(10, "node.exe", @"node C:\x\node_modules\@google\gemini-cli\dist\index.js"));
        Assert.Equal("GitHub Copilot CLI", Name(11, "copilot.exe", "copilot"));
        Assert.Null(Name(12, "Copilot.exe", "Copilot.exe"));
        Assert.Equal("Cursor CLI", Name(13, "node.exe", "node.exe index.js"));   // started by a relative path
        Assert.Null(Name(14, "cmd.exe", "cmd"));
        Assert.Equal(new[] { 10, 11, 12, 13 }, asked);   // no other name is asked for
    }

    [Fact]
    public void The_place_is_not_taken_when_the_PID_changed_hands_while_it_was_read_or_the_process_is_gone()
    {
        long now = DateTime.UtcNow.ToFileTimeUtc();
        int reads = 0;
        var reused = new EtwEventMapper(new AttributionClock(), pid => new ProcessIdentity(pid, now + reads++), null, _ => Winget);
        Assert.Null(reused.Birth(11, 1, "copilot.exe", "copilot", DateTime.Now, 0, rundown: true)!.ImagePath);
        var gone = new EtwEventMapper(new AttributionClock(), _ => null, null, _ => Winget);
        Assert.Null(gone.Birth(11, 1, "copilot.exe", "copilot", DateTime.Now, 0, rundown: false)!.ImagePath);
    }
}
