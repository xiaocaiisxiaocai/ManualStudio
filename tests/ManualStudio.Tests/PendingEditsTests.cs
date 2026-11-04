using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;

namespace ManualStudio.Tests;

/// <summary>
/// Pages whose state cannot be saved (the reference-import preview, the review notes) ask only for a discard, and the
/// discard must really clear the page or the same prompt returns on every later visit.
/// </summary>
public sealed class PendingEditsTests
{
    private sealed class Work : IUnsavedWork
    {
        public bool HasUnsavedChanges { get; set; } = true;
        public bool CanSave { get; set; } = true;
        public int Saves { get; private set; }
        public int Discards { get; private set; }

        public Task<bool> TrySavePendingAsync()
        {
            Saves++;
            return Task.FromResult(true);
        }

        public void DiscardPending() => Discards++;
    }

    [Fact]
    public async Task Discarding_an_unsavable_page_clears_it_and_allows_leaving()
    {
        var dialogs = new AutoDialogs(null!) { NextConfirm = true };
        var work = new Work { CanSave = false };

        Assert.True(await PendingEdits.ResolveAsync(dialogs, work, "离开此页面前，要保存当前修改吗？"));
        Assert.Equal(0, work.Saves);
        Assert.Equal(1, work.Discards);
    }

    [Fact]
    public async Task Cancelling_the_discard_keeps_the_page()
    {
        var dialogs = new AutoDialogs(null!) { NextConfirm = false };
        var work = new Work { CanSave = false };

        Assert.False(await PendingEdits.ResolveAsync(dialogs, work, "离开此页面前，要保存当前修改吗？"));
        Assert.Equal(0, work.Discards);
    }

    [Fact]
    public async Task A_savable_page_uses_the_three_way_prompt_not_the_discard_prompt()
    {
        var dialogs = new AutoDialogs(null!) { NextSave = SaveDecision.Save };
        var work = new Work();

        Assert.True(await PendingEdits.ResolveAsync(dialogs, work, "离开此页面前，要保存当前修改吗？"));
        Assert.Equal(1, work.Saves);
        Assert.Equal(0, work.Discards);
    }
}
