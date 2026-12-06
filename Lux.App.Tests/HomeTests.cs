using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Lux.App.Fake;
using Lux.App.ViewModels;
using Lux.App.Views;
using Xunit;

namespace Lux.App.Tests;

/// <summary>The Home page: the start page, its first-run state, and "Continue editing" with the newest captures. (The camera card and
/// "Import all": CameraTests.) Screens: <c>Paths.Shots</c>, home-*.</summary>
public sealed class HomeTests
{
    [AvaloniaFact]
    public async Task Home_is_the_start_page_and_says_how_to_begin_on_an_empty_library()
    {
        await using var h = await Harness.CreateAsync(new FakeLibraryOptions { Empty = true }, page: null);
        Assert.Equal(Page.Home, h.Vm.CurrentPage);
        Assert.True(h.Window.FindControl<HomeView>("HomePage")!.IsEffectivelyVisible);
        Assert.True(h.Vm.IsFirstRun);
        Assert.Equal("Add your Light L16 photos to get started.", h.Vm.HomeSubtitle);
        Assert.Contains(h.Vm.Greeting, new[] { "Good morning", "Good afternoon", "Good evening" });
        Assert.True(h.Vm.HomeNoCamera);
        Assert.Equal("Connect your L16", h.Vm.HomeHeroTitle);
        Assert.False(h.Vm.HasHomeRecent);
        var home = h.Window.FindControl<HomeView>("HomePage")!;
        Assert.False(home.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "RecentRow").IsVisible);
        h.Shot("home-01-first-run");
        h.Window.Width = 960; h.Window.Height = 600;
        await h.SettleAsync();
        h.Shot("home-01b-first-run-960");
    }

    [AvaloniaFact]
    public async Task Home_lists_the_newest_captures_and_opens_one_in_edit()
    {
        await using var h = await Harness.CreateAsync(new FakeLibraryOptions { SeedJobs = false, ThumbnailDelayMs = 0 }, page: null);
        await h.SettleAsync(() => h.Vm.HasHomeRecent);
        Assert.True(h.Vm.IsHome);
        Assert.Equal(5, h.Vm.HomeRecent.Count);
        var times = h.Vm.HomeRecent.Select(c => c.Item.CaptureTime ?? DateTime.MinValue).ToList();
        Assert.Equal(times.OrderByDescending(t => t), times);
        Assert.StartsWith("Your library has ", h.Vm.HomeSubtitle);
        await h.SettleAsync();
        h.Shot("home-03-library");

        var first = h.Vm.HomeRecent[0];
        h.Vm.OpenRecentCommand.Execute(first);
        await h.SettleAsync(() => h.Vm.Develop.Item != null);
        Assert.True(h.Vm.IsDevelop);
        Assert.Equal(first.Id, h.Vm.Develop.Item!.Id);

        // Ctrl+Shift+H brings Home back (Ctrl+0 stays Edit's fit-to-window)
        var gesture = h.Window.KeyBindings.Single(k => k.Gesture.ToString() == "Ctrl+Shift+H");
        gesture.Command.Execute(gesture.CommandParameter);
        Assert.True(h.Vm.IsHome);
    }
}
