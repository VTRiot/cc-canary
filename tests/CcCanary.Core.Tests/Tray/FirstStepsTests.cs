using System.Text.Json;
using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Tray;

namespace CcCanary.Core.Tests.Tray;

// Using it from the screen only: what the status window asks a new user to do next, and what the buttons of the detection window tell the confirmation exe.
public class FirstStepsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    private static StatusResponse Resp(bool? passwordSet, int places) => new(
        OverallState.S3Watching, ServiceCondition.Watching, TrayIcon.Watching,
        Enumerable.Range(0, places).Select(i => new PlaceStatus(@"C:\p" + i, PlaceState.P2Watching, 256, 256, T0)).ToList(),
        "t", T0, PasswordSet: passwordSet);

    [Theory]
    [InlineData(false, 0, true, StatusViewModel.PasswordGuide, false)]
    [InlineData(false, 1, true, StatusViewModel.PasswordGuide, false)]
    [InlineData(true, 0, false, StatusViewModel.PlaceGuide, true)]
    [InlineData(true, 1, false, null, false)]
    [InlineData(null, 0, false, StatusViewModel.PlaceGuide, true)]   // an older service: nothing about the password
    [InlineData(null, 1, false, null, false)]
    public void The_guide_asks_for_the_password_first_and_then_for_a_place(bool? set, int places, bool needed, string? guide, bool addProminent)
    {
        foreach (var condition in Enum.GetValues<ServiceCondition>())
        {
            var vm = StatusViewModel.FromResponse(Resp(set, places) with { Condition = condition }, TimeZoneInfo.Utc);
            Assert.Equal((needed, guide, addProminent), (vm.PasswordNeeded, vm.Guide, vm.AddPlaceProminent));
        }
    }

    [Fact]
    public void Without_an_answer_from_the_service_no_first_step_is_said()
    {
        var vm = StatusViewModel.FromResponse(null, TimeZoneInfo.Utc);
        Assert.Equal((false, (string?)null, false), (vm.PasswordNeeded, vm.Guide, vm.AddPlaceProminent));
    }

    [Fact]
    public void The_guide_words_are_the_ordered_ones()
    {
        Assert.Equal("はじめに、パスワードを決めてください", StatusViewModel.PasswordGuide);
        Assert.Equal("守るフォルダを足してください", StatusViewModel.PlaceGuide);
        Assert.Equal("パスワードを変更", StatusViewModel.PasswordButton);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public void The_password_field_crosses_the_pipe_as_it_is(bool? set)
    {
        var json = JsonSerializer.Serialize(Resp(set, 0), IpcProtocol.Json);
        Assert.Equal(set, JsonSerializer.Deserialize<StatusResponse>(json, IpcProtocol.Json)!.PasswordSet);
    }

    [Fact]
    public void An_answer_without_the_field_reads_as_not_told()
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(Resp(false, 0), IpcProtocol.Json))!.AsObject();
        Assert.True(node.Remove(nameof(StatusResponse.PasswordSet)));
        var old = JsonSerializer.Deserialize<StatusResponse>(node.ToJsonString(), IpcProtocol.Json)!;
        Assert.Null(old.PasswordSet);
        Assert.False(StatusViewModel.FromResponse(old, TimeZoneInfo.Utc).PasswordNeeded);
    }

    [Theory]
    [InlineData(DetectionViewModel.TerminateButton, ConfirmMode.Terminate)]
    [InlineData(DetectionViewModel.UnfreezeButton, ConfirmMode.Unfreeze)]
    public void An_answer_button_opens_the_confirmation_exe_at_its_operation(string button, ConfirmMode mode)
    {
        var o = ConfirmFlow.Parse([DetectionViewModel.ArgumentsFor(button)!]);
        Assert.Null(o.Error);
        Assert.Equal(mode, o.Mode);
    }

    [Fact]
    public void The_other_button_chooses_nothing_and_the_password_button_opens_at_the_password()
    {
        Assert.Null(DetectionViewModel.ArgumentsFor(DetectionViewModel.ConfirmButton));
        var o = ConfirmFlow.Parse([ConfirmArgs.Password]);
        Assert.Null(o.Error);
        Assert.Equal(ConfirmMode.SetPassword, o.Mode);
    }
}
