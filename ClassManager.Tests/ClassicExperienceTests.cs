using ClassManager.App.Models;
using ClassManager.App.Services;
using ClassManager.App.ViewModels;
using System.Text.Json;
using Wpf.Ui.Controls;
using Xunit;

namespace ClassManager.Tests;

public sealed class ClassicExperienceTests
{
    private static readonly Student[] Roster = { new("张三", 95), new("李四", 82), new("王五", 77) };
    private sealed class Settings : ISettingsService
    {
        public string SettingsFilePath => "";
        public AppSettings Current { get; } = new();
        public void Load() { }
        public void Save() { }
    }
    private sealed class Shell : IShell
    {
        public void SetStatus(string message) { }
        public void SetCurrentModule(string moduleName) { }
        public void ShowToast(string title, string message, ControlAppearance appearance) { }
        public Task ImportRosterAsync() => Task.CompletedTask;
    }

    [Fact]
    public async Task Roll_animation_commits_exactly_once_after_visual_frames()
    {
        var service = new RollCallService(); service.LoadRoster(Roster);
        var frames = 0;
        var vm = new RollCallViewModel(new Shell(), service, new Settings(), (_, _) =>
        { frames++; Assert.Empty(service.History); return Task.CompletedTask; });
        await vm.RollCommand.ExecuteAsync(null);
        Assert.Equal(6, frames);
        var record = Assert.Single(service.History);
        Assert.Equal(record.StudentName, vm.ResultText);
        Assert.Equal(record.StudentName, vm.CurrentStudent!.Name);
        Assert.Equal(1, vm.Called);
        Assert.False(vm.IsRolling);
    }

    [Fact]
    public async Task Repeated_roll_and_cancellation_do_not_create_extra_records()
    {
        var service = new RollCallService(); service.LoadRoster(Roster);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = new RollCallViewModel(new Shell(), service, new Settings(), (_, ct) => gate.Task.WaitAsync(ct));
        var first = vm.RollCommand.ExecuteAsync(null);
        Assert.True(vm.IsRolling);
        Assert.False(vm.RollCommand.CanExecute(null));
        await vm.RollCommand.ExecuteAsync(null);
        Assert.Empty(service.History);
        vm.CancelAnimation();
        await first;
        Assert.Empty(service.History);
        Assert.False(vm.HasResult);
        Assert.False(vm.IsRolling);
    }

    [Fact]
    public async Task Sequential_and_disabled_effects_skip_random_visuals()
    {
        var service = new RollCallService(); service.LoadRoster(Roster);
        var frames = 0;
        var vm = new RollCallViewModel(new Shell(), service, new Settings(), (_, _) => { frames++; return Task.CompletedTask; }) { Mode = RollCallMode.Sequential };
        await vm.RollCommand.ExecuteAsync(null);
        Assert.Equal("张三", vm.ResultText);
        Assert.Equal("顺序点名", vm.RollButtonText);
        vm.EffectMode = RollEffectMode.None;
        await vm.RollCommand.ExecuteAsync(null);
        Assert.Equal("李四", vm.ResultText);
        Assert.Equal(0, frames);
        Assert.Equal(2, service.History.Count);
    }

    [Fact]
    public async Task Uncalled_animation_never_commits_a_previously_called_student()
    {
        var service = new RollCallService(); service.LoadRoster(Roster);
        var vm = new RollCallViewModel(new Shell(), service, new Settings(), (_, _) => Task.CompletedTask) { Mode = RollCallMode.UncalledOnly };
        for (var i = 0; i < Roster.Length + 1; i++) await vm.RollCommand.ExecuteAsync(null);
        Assert.Equal(Roster.Length, service.History.Count);
        Assert.Equal(Roster.Length, service.History.Select(h => h.StudentName).Distinct().Count());
    }

    [Fact]
    public void Undo_restores_layout_gaps_labels_and_platform_seats()
    {
        var layout = new SeatLayout();
        layout.Set(0, 0, "张三"); layout.Set(-1, 0, "李四"); layout.SetColumnGap(0, 42); layout.ShowHeaders = false;
        var undo = new SeatUndoHistory(); var before = undo.Capture(layout, "调整布局");
        layout.Resize(1, 1); layout.ClearAll(); layout.ShowHeaders = true;
        undo.RecordIfChanged(before, layout);
        Assert.Equal("调整布局", undo.Undo(layout));
        Assert.Equal(6, layout.Rows); Assert.Equal(8, layout.Cols);
        Assert.Equal(42, layout.ColumnGaps[0]); Assert.False(layout.ShowHeaders);
        Assert.Equal("张三", layout.Get(0, 0)); Assert.Equal("李四", layout.Get(-1, 0));
        Assert.False(undo.CanUndo);
    }

    [Fact]
    public void No_op_does_not_consume_undo_and_history_is_bounded()
    {
        var layout = new SeatLayout(); var undo = new SeatUndoHistory(2);
        undo.RecordIfChanged(undo.Capture(layout, "无变化"), layout);
        Assert.False(undo.CanUndo);
        for (var i = 0; i < 3; i++) { var before = undo.Capture(layout, "操作" + i); layout.Set(0, 0, "学生" + i); undo.RecordIfChanged(before, layout); }
        Assert.NotNull(undo.Undo(layout)); Assert.NotNull(undo.Undo(layout)); Assert.Null(undo.Undo(layout));
        Assert.Equal("学生0", layout.Get(0, 0));
    }

    [Fact]
    public void Drag_clear_auto_arrange_and_layout_changes_can_be_undone()
    {
        var service = new SeatingService(); service.LoadRoster(Roster);
        var vm = new SeatViewModel(new Shell(), service, new ExportService(), new Settings());
        vm.AssignStudentToSeat("张三", 0, 0);
        Assert.True(vm.CanUndo); Assert.True(vm.StudentChips[0].IsSeated);
        vm.AssignStudentToSeat("李四", 0, 0); // 不覆盖已占座位。
        Assert.Equal("张三", service.Layout.Get(0, 0));
        vm.AssignStudentToSeat("张三", -1, 1);
        Assert.Null(service.Layout.Get(0, 0));
        vm.UndoCommand.Execute(null); Assert.Equal("张三", service.Layout.Get(0, 0));
        vm.ClearSeatCommand.Execute(new SeatPosition(0, 0)); Assert.False(vm.StudentChips[0].IsSeated);
        vm.UndoCommand.Execute(null); Assert.True(vm.StudentChips[0].IsSeated);
        vm.SnakeCommand.Execute(null); Assert.Equal(3, service.Layout.OccupiedSeats);
        vm.UndoCommand.Execute(null); Assert.Equal(1, service.Layout.OccupiedSeats);
        vm.Rows = 1; vm.Cols = 1; vm.UpdateLayoutCommand.Execute(null);
        vm.UndoCommand.Execute(null); Assert.Equal(6, vm.Rows); Assert.Equal(8, vm.Cols);
    }

    [Fact]
    public void Animation_preferences_round_trip_and_old_settings_have_defaults()
    {
        var settings = new AppSettings { RollEffect = RollEffectMode.Lively, RollSound = true };
        var restored = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings, SettingsService.JsonOptions), SettingsService.JsonOptions)!;
        Assert.Equal(RollEffectMode.Lively, restored.RollEffect); Assert.True(restored.RollSound);
        var old = JsonSerializer.Deserialize<AppSettings>("{}", SettingsService.JsonOptions)!;
        Assert.Equal(RollEffectMode.Light, old.RollEffect); Assert.False(old.RollSound);
    }
}
