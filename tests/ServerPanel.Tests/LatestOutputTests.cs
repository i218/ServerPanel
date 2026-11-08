using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using ServerPanel.App.Models;
using ServerPanel.App.Services;
using ServerPanel.App.ViewModels;

namespace ServerPanel.Tests;

public sealed class LatestOutputTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TailIsBoundedOrderedAndIsolated(bool persistent) => Run(persistent, (registry, store, _) =>
    {
        registry.RecordHeartbeat("host", new HeartbeatRequest("Host"));
        registry.RecordHeartbeat("other", new HeartbeatRequest("Other"));
        for (var batch = 0; batch < 7; batch++)
            registry.RecordOutput("host", new OutputBatchRequest(Enumerable.Range(batch * 100, 100)
                .Select(index => new OutputLineRequest(index.ToString())).ToArray()));
        var tail = registry.GetOutput("HOST");
        Assert.Equal(500, tail.Count);
        Assert.Equal("200", tail[0].Text);
        Assert.Equal("699", tail[^1].Text);
        Assert.True(tail.Zip(tail.Skip(1), (a, b) => a.Sequence < b.Sequence).All(value => value));
        Assert.Empty(registry.GetOutput("other"));
        Assert.Equal(2, registry.GetOutput("host", 2).Count);
        if (store is not null)
        {
            store.AppendOutput("service", "host", [new OutputLineRequest("local", "stderr")]);
            Assert.Single(store.GetOutput("service", "host"));
            Assert.Equal(500, registry.GetOutput("host").Count);
        }
        Assert.Empty(registry.GetCommandHistory("host"));
    });

    [Fact]
    public void ValidationIsAtomicAndSessionAware() => Run(false, (registry, _, _) =>
    {
        var session = Guid.NewGuid().ToString("N");
        registry.RecordHeartbeat("host", new HeartbeatRequest("Host", SessionId: session));
        Assert.Throws<InvalidOperationException>(() => registry.RecordOutput("host", new OutputBatchRequest([new("wrong session")])));
        Assert.Throws<KeyNotFoundException>(() => registry.RecordOutput("unknown", new OutputBatchRequest([new("unknown")])));
        foreach (var lines in new IReadOnlyList<OutputLineRequest>[]
        {
            [], [new("valid"), new("bad", "shell")], [new(new string('x', 4001))],
            [new("bad\0text")], [new("two\nlines")], [new("two\rlines")], Enumerable.Range(0, 101).Select(_ => new OutputLineRequest("x")).ToArray(), null!
        }) Assert.Throws<ArgumentException>(() => registry.RecordOutput("host", new OutputBatchRequest(lines, session)));
        Assert.Empty(registry.GetOutput("host"));
        registry.RecordOutput("host", new OutputBatchRequest([new("literal <script>not executable</script>", "log")], session));
        Assert.Equal("literal <script>not executable</script>", Assert.Single(registry.GetOutput("host")).Text);
    });

    [Fact]
    public void TailSurvivesRestartAndBackup() => Run(true, (registry, store, directory) =>
    {
        registry.RecordHeartbeat("host", new HeartbeatRequest("Host"));
        registry.RecordOutput("host", new OutputBatchRequest([new("persistent", "stderr")]));
        using (var reopened = new SqlitePanelStore(store!.DatabasePath))
            Assert.Equal("persistent", Assert.Single(reopened.GetOutput("host", "host")).Text);
        var backup = Path.Combine(directory, "backup.db");
        store!.CreateBackup(backup);
        var restored = Path.Combine(directory, "restored.db");
        SqlitePanelStore.RestoreToNewDatabase(backup, restored);
        using var restore = new SqlitePanelStore(restored);
        Assert.Equal("stderr", Assert.Single(restore.GetOutput("host", "host")).Stream);
    });

    [Fact]
    public void ViewModelShowsSelectedTailWithoutCrossingSelections() => Run(false, (registry, _, _) =>
    {
        registry.RecordHeartbeat("a", new HeartbeatRequest("A"));
        registry.RecordHeartbeat("b", new HeartbeatRequest("B"));
        registry.RecordOutput("a", new OutputBatchRequest([new("only A")]));
        registry.RecordOutput("b", new OutputBatchRequest([new("only B")]));
        using var manager = new ManagedServiceManager(null);
        using var model = new MainWindowViewModel(registry, manager, startStatusTimer: false);
        model.SelectedHost = new HostItemViewModel(registry.GetHost("a")!);
        model.DetailsTabIndex = 1;
        Assert.Contains("only A", model.OutputText);
        Assert.DoesNotContain("only B", model.OutputText);
        model.SelectedHost = new HostItemViewModel(registry.GetHost("b")!);
        Assert.Contains("only B", model.OutputText);
        Assert.DoesNotContain("only A", model.OutputText);
        Assert.True(model.HasDetailsSelection);
        model.OpenSelectedRecordCommand.Execute(null);
        Assert.Equal(0, model.DetailsTabIndex);
        model.NavigateCommand.Execute("Events");
        Assert.False(model.HasDetailsSelection);
        Assert.Empty(model.OutputText);
    });

    [Fact]
    public async Task ApiAcceptsAndReturnsOutput()
    {
        var registry = new HostRegistry();
        var session = Guid.NewGuid().ToString("N");
        registry.RecordHeartbeat("host", new HeartbeatRequest("Host", SessionId: session));
        await using var server = new PanelApiServer(registry, 0);
        await server.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(server.ListeningAddress!) };
        using var wrong = await client.PostAsJsonAsync("/api/hosts/host/output", new OutputBatchRequest([new("wrong")]));
        Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
        using var accepted = await client.PostAsJsonAsync("/api/hosts/host/output", new OutputBatchRequest([new("hello", "stdout")], session));
        Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
        var tail = await client.GetFromJsonAsync<OutputLine[]>("/api/hosts/host/output?limit=500");
        Assert.Equal("hello", Assert.Single(tail!).Text);
        using var invalid = await client.PostAsJsonAsync("/api/hosts/host/output", new OutputBatchRequest([new("x", "bad")], session));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task LocalProcessCapturesBothStreamsInDatabase()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var store = new SqlitePanelStore(Path.Combine(directory, "panel.db"));
            using var manager = new ManagedServiceManager(store);
            var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            var profile = manager.AddExecutable(executable);
            manager.UpdateLaunchSettings(profile.Id,
                "-NoProfile -Command \"[Console]::Out.WriteLine('captured-out'); [Console]::Error.WriteLine('captured-err'); Start-Sleep -Seconds 30\"",
                directory, "Tests", false, 3, "", true, 3);
            manager.Start(profile.Id);
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (manager.GetOutput(profile.Id).Count < 2 && DateTime.UtcNow < deadline) await Task.Delay(100);
                Assert.Contains(manager.GetOutput(profile.Id), line => line.Stream == "stdout" && line.Text == "captured-out");
                Assert.Contains(manager.GetOutput(profile.Id), line => line.Stream == "stderr" && line.Text == "captured-err");
            }
            finally { manager.Stop(profile.Id); }
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public void ViewModelUpdatesRepeatCountWhileKeepingRawOutputComplete() => Run(false, (registry, _, _) =>
    {
        registry.RecordHeartbeat("host", new HeartbeatRequest("Host"));
        registry.RecordOutput("host", new OutputBatchRequest([new("Saving finish"), new("Saving finish")]));
        using var manager = new ManagedServiceManager(null);
        using var model = new MainWindowViewModel(registry, manager, startStatusTimer: false);
        model.SelectedHost = new HostItemViewModel(registry.GetHost("host")!);
        model.DetailsTabIndex = 1;
        Assert.Equal(2, Assert.Single(Assert.Single(model.OutputGroups).Lines).Count);
        registry.RecordOutput("host", new OutputBatchRequest([new("Saving finish")]));
        model.DetailsTabIndex = 0;
        model.DetailsTabIndex = 1;
        Assert.Equal(3, Assert.Single(Assert.Single(model.OutputGroups).Lines).Count);
        Assert.Equal(3, model.OutputText.Split("Saving finish").Length - 1);
        Assert.Equal(3, registry.GetOutput("host").Count);
    });

    private static void Run(bool persistent, Action<HostRegistry, SqlitePanelStore?, string> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var store = persistent ? new SqlitePanelStore(Path.Combine(directory, "panel.db")) : null;
            test(new HostRegistry(store), store, directory);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }
}
