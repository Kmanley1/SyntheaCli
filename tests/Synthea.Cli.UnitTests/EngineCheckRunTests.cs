using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Synthea.Cli;
using Xunit;

namespace Synthea.Cli.UnitTests;

// `run` with the real JarManager and a fake Java: whatever goes wrong with the
// cached engine, a file that fails the integrity check must never be started,
// and the exit code must be the documented one. (F-009)
//
// These tests capture Console.Out and Console.Error, which the whole process
// shares, so they run on their own and not beside the other test classes.
[CollectionDefinition("Captures the console", DisableParallelization = true)]
public sealed class CapturesTheConsole
{
}

[Collection("Captures the console")]
public sealed class EngineCheckRunTests : IDisposable
{
    private static readonly byte[] Good = { 1, 2, 3 };
    private static readonly byte[] Bad = { 6, 6, 6 };

    private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
    private readonly RecordingRunner _runner = new();
    private readonly string _jar;

    public EngineCheckRunTests()
    {
        var cache = Directory.CreateDirectory(Path.Combine(_root, "Synthea.Cli"));
        _jar = Path.Combine(cache.FullName, "synthea-v4.0.0-with-dependencies.jar");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public async Task GoodCachedEngine_IsStarted_WithoutTheNetwork()
    {
        File.WriteAllBytes(_jar, Good);
        var net = new Net(null);

        Assert.Equal(0, (await Run(net)).Code);

        Assert.Equal(Good, _runner.StartedBytes);
        Assert.Equal(0, net.Calls);
    }

    [Fact]
    public async Task BadCachedEngine_IsReplaced_AndTheFreshOneIsStarted()
    {
        File.WriteAllBytes(_jar, Bad);

        Assert.Equal(0, (await Run(new Net(Good))).Code);

        Assert.Equal(Good, _runner.StartedBytes);
        // The rejected file is kept: it may be an engine somebody put there on purpose.
        Assert.Equal(Bad, File.ReadAllBytes(_jar + ".rejected"));
    }

    [Fact]
    public async Task BadCachedEngine_Offline_Exits3_AndStartsNothing()
    {
        File.WriteAllBytes(_jar, Bad);

        var (code, _, err) = await Run(new Net(null));

        Assert.Equal(3, code);
        Assert.Contains("Failed to download", err, StringComparison.Ordinal);
        Assert.Null(_runner.StartedBytes);
    }

    [Fact]
    public async Task BadCachedEngine_RefreshOffline_Exits3_AndStartsNothing()
    {
        // --refresh leaves the old file in place until the download is ready, so a
        // "fall back to the cached engine when offline" shortcut would start it.
        File.WriteAllBytes(_jar, Bad);

        Assert.Equal(3, (await Run(new Net(null), "--refresh")).Code);

        Assert.Null(_runner.StartedBytes);
    }

    [Fact]
    public async Task CachedEngineThatCannotBeRead_IsReplaced()
    {
        File.WriteAllBytes(_jar, Bad);
        var net = new Net(Good);
        // On Windows another program that is writing the file makes it unreadable here.
        using (new FileStream(_jar, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            Assert.Equal(0, (await Run(net)).Code);
        }

        Assert.Equal(1, net.Calls);
        Assert.Equal(Good, _runner.StartedBytes);
    }

    [Fact]
    public async Task BadCachedEngine_IsReplaced_WhileAnotherRunIsStillCheckingIt()
    {
        File.WriteAllBytes(_jar, Bad);
        using var otherRun = JarManager.OpenForCheck(_jar);

        Assert.Equal(0, (await Run(new Net(Good))).Code);

        Assert.Equal(Good, _runner.StartedBytes);
    }

    [Fact]
    public async Task Download_IsWrittenInTheCacheFolder_AndLeavesNothingBehind()
    {
        // Same folder means the last step is a rename. From another disk it would be
        // a slow copy, and a second run could pick up the half-written engine.
        var cache = Path.GetDirectoryName(_jar)!;
        var duringSave = Array.Empty<string>();
        var progress = new SyncProgress(() => duringSave = Directory.GetFiles(cache));

        await NewJarManager(new Net(Good)).EnsureJarAsync(prog: progress);

        Assert.Single(duringSave);
        Assert.NotEqual(_jar, duringSave[0]);
        Assert.Equal(new[] { _jar }, Directory.GetFiles(cache));
    }

    [Fact]
    public async Task BadCachedEngine_AndBadDownload_Exits3_AndStartsNothing()
    {
        File.WriteAllBytes(_jar, Bad);

        var (code, _, err) = await Run(new Net(new byte[] { 9 }));

        Assert.Equal(3, code);
        Assert.Contains("integrity check failed", err, StringComparison.Ordinal);
        Assert.Null(_runner.StartedBytes);
    }

    [Fact]
    public async Task BadCachedEngine_ThatCannotBeMoved_Exits2_BeforeDownloading()
    {
        File.WriteAllBytes(_jar, Bad);
        // A folder with that name blocks the move on every OS.
        Directory.CreateDirectory(_jar + ".rejected");
        var net = new Net(Good);

        var (code, _, err) = await Run(net);

        Assert.Equal(2, code);
        Assert.Contains("could not be moved aside", err, StringComparison.Ordinal);
        Assert.Equal(0, net.Calls);
        Assert.Null(_runner.StartedBytes);
    }

    [Fact]
    public async Task BadCachedEngine_HeldByAnotherProgram_OnWindows_Exits2_BeforeDownloading()
    {
        // Linux and macOS can move a file that is in use, so there it is simply replaced.
        if (!OperatingSystem.IsWindows()) return;
        File.WriteAllBytes(_jar, Bad);
        using var held = new FileStream(_jar, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var net = new Net(Good);

        Assert.Equal(2, (await Run(net)).Code);

        Assert.Equal(0, net.Calls);
        Assert.Null(_runner.StartedBytes);
    }

    [Fact]
    public async Task DownloadThatCannotBeSaved_Exits2_AndStartsNothing()
    {
        var net = new Net(Good) { BeforeReply = () => Directory.CreateDirectory(_jar) };

        var (code, _, err) = await Run(net);

        Assert.Equal(2, code);
        Assert.Contains("Could not save", err, StringComparison.Ordinal);
        Assert.Null(_runner.StartedBytes);
    }

    [Fact]
    public async Task TwoFirstRunsAtOnce_TheSecondUsesTheFirstOnesEngine()
    {
        // While this run downloads, another one saves the engine and Java opens it.
        FileStream? held = null;
        var net = new Net(Good)
        {
            BeforeReply = () =>
            {
                File.WriteAllBytes(_jar, Good);
                held = new FileStream(_jar, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            }
        };
        try
        {
            Assert.Equal(0, (await Run(net)).Code);
        }
        finally
        {
            held?.Dispose();
        }
        Assert.Equal(Good, _runner.StartedBytes);
    }

    [Fact]
    public async Task DryRun_PrintsTheEngineRunWouldUse_NotTheNewestFile()
    {
        File.WriteAllBytes(_jar, Good);
        var other = Path.Combine(Path.GetDirectoryName(_jar)!, "other-with-dependencies.jar");
        File.WriteAllBytes(other, Bad);
        File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(1));

        var (code, output, _) = await Run(new Net(null), "--dry-run");

        Assert.Equal(0, code);
        Assert.Contains(_jar, output, StringComparison.Ordinal);
        Assert.DoesNotContain(other, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DryRun_PrintsTheEngineGivenWithJar()
    {
        File.WriteAllBytes(_jar, Good);
        var mine = Path.Combine(_root, "mine.jar");
        File.WriteAllBytes(mine, Bad);

        // A relative path is printed in full, as `run` passes it to Java.
        var given = Path.GetRelativePath(Environment.CurrentDirectory, mine);
        var (code, output, _) = await Run(new Net(null), "--jar", given, "--dry-run");

        Assert.Equal(0, code);
        Assert.Contains(mine, output, StringComparison.Ordinal);
        Assert.DoesNotContain(_jar, output, StringComparison.Ordinal);
    }

    private JarManager NewJarManager(Net net)
        => new(new HttpClient(net), _root, syntheaSha256: Convert.ToHexString(SHA256.HashData(Good)));

    private sealed class SyncProgress : IProgress<(long downloaded, long total)>
    {
        private readonly Action _onReport;
        public SyncProgress(Action onReport) => _onReport = onReport;
        public void Report((long downloaded, long total) value) => _onReport();
    }

    private async Task<(int Code, string Out, string Err)> Run(Net net, params string[] extra)
    {
        var sc = new ServiceCollection();
        sc.AddSingleton<IProcessRunner>(_runner);
        sc.AddSingleton<IJavaDetector>(new Java17());
        sc.AddSingleton<IJarSource>(NewJarManager(net));
        await using var services = sc.BuildServiceProvider();

        var args = new List<string> { "run", "--output", Path.Combine(_root, "out") };
        args.AddRange(extra);
        var (oldOut, oldErr) = (Console.Out, Console.Error);
        using var output = new StringWriter();
        using var error = new StringWriter();
        Console.SetOut(output);
        Console.SetError(error);
        try
        {
            var code = await Program.RunAsync(args.ToArray(), services);
            return (code, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
        }
    }

    // payload null = offline.
    private sealed class Net : HttpMessageHandler
    {
        private readonly byte[]? _payload;
        public Net(byte[]? payload) => _payload = payload;
        public int Calls { get; private set; }
        public Action? BeforeReply { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (_payload is null) throw new HttpRequestException("offline");
            BeforeReply?.Invoke();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_payload) });
        }
    }

    // Records the bytes of the JAR that "Java" was asked to run.
    private sealed class RecordingRunner : IProcessRunner
    {
        public byte[]? StartedBytes { get; private set; }

        public IProcess Start(ProcessStartInfo psi)
        {
            StartedBytes = File.ReadAllBytes(psi.ArgumentList[psi.ArgumentList.IndexOf("-jar") + 1]);
            return new Finished();
        }

        private sealed class Finished : IProcess
        {
            public StreamReader StandardOutput { get; } = new(new MemoryStream());
            public StreamReader StandardError { get; } = new(new MemoryStream());
            public Task WaitForExitAsync() => Task.CompletedTask;
            public int ExitCode => 0;
            public void Dispose() { }
        }
    }

    private sealed class Java17 : IJavaDetector
    {
        public Task<JavaProbeResult> ProbeAsync(string javaPath, CancellationToken token = default)
            => Task.FromResult(new JavaProbeResult(true, 17, "17", null));
    }
}
