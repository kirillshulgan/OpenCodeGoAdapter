using System.ComponentModel.DataAnnotations;

namespace Adapter.Core.Tests;

public sealed class SettingsTests : CoreFixture
{
    [Fact]
    public void LanguagesHaveSameKeysAndFallbackToEnglish()
    {
        var language = Language;
        Assert.Empty(language.GetMissingKeys("ru"));
        Assert.Equal(language.GetTranslationCount("en"), language.GetTranslationCount("ru"));
        language.SetLanguage("ru");
        Assert.Equal("Help", language.Get("Help.Title", "unknown"));
        Assert.Equal("unknown.key", language["unknown.key"]);
        Assert.Equal("ru", language.CurrentLanguage);
    }

    [Fact]
    public async Task InvalidAndCancelledUpdatesPreserveFileAndLiveSettings()
    {
        var expected = Settings.Current with
        {
            Language = "en", RefreshIntervalMs = 321,
            Metrics = new() { TTFT = false }, Diagnostics = new() { ShowHealthChecks = true }
        };
        await Settings.SaveAsync(expected);
        var bytes = await File.ReadAllBytesAsync(Settings.SettingsPath);
        using var reloaded = CreateSettings();
        await reloaded.LoadAsync();
        Assert.Equal(expected, reloaded.Current);
        await Assert.ThrowsAsync<ValidationException>(() =>
            Settings.SaveAsync(expected with { RefreshIntervalMs = 0 }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Settings.SaveAsync(expected with { Language = "ru" }, new CancellationToken(true)));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Settings.SettingsPath));
        Assert.Equal(expected, Settings.Current);
        Assert.Empty(Directory.GetFiles(Paths.DirectoryPath, "*.tmp"));
    }

    [Fact]
    public async Task ReadersOnlySeeCompleteSettingsDuringConcurrentSaves()
    {
        var a = Settings.Current with { Language = "en", RefreshIntervalMs = 100, UseColors = true };
        var b = Settings.Current with { Language = "ru", RefreshIntervalMs = 500, UseColors = false };
        await Settings.SaveAsync(a);
        var writes = Task.WhenAll(Enumerable.Range(0, 24).Select(i => Settings.SaveAsync(i % 2 == 0 ? b : a)));
        async Task ReadSnapshot()
        {
            await using var file = new FileStream(Settings.SettingsPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var json = await JsonDocument.ParseAsync(file);
            var pair = (json.RootElement.GetProperty("UseColors").GetBoolean(),
                json.RootElement.GetProperty("RefreshIntervalMs").GetInt32());
            Assert.True(pair is (true, 100) or (false, 500));
            var snapshot = Settings.Current;
            Assert.True((snapshot.Language, snapshot.RefreshIntervalMs) is ("en", 100) or ("ru", 500));
        }

        do
        {
            await ReadSnapshot();
            await Task.Delay(1);
        } while (!writes.IsCompleted);
        await writes;
        Assert.Empty(Directory.GetFiles(Paths.DirectoryPath, "*.tmp"));
    }

    [Fact]
    public async Task BriefWindowsReaderLockDoesNotLoseAnUpdate()
    {
        await Settings.SaveAsync(Settings.Current);
        var next = Settings.Current with { RefreshIntervalMs = 740 };
        Task save;
        using (var reader = File.OpenRead(Settings.SettingsPath))
        {
            save = Settings.SaveAsync(next);
            await Task.Delay(35);
            if (OperatingSystem.IsWindows())
            {
                Assert.False(save.IsCompleted);
                Assert.NotEqual(next, Settings.Current);
            }
        }
        await save;
        Assert.Equal(next, Settings.Current);
        await Settings.ReloadAsync();
        Assert.Equal(next, Settings.Current);
    }
}
