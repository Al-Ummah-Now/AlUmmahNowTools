using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>
/// Pause new uploads (also "stop after the current files"): what is encoding or uploading finishes, nothing that has
/// not started encoding or uploading starts (even if its local hash already ran ahead), and Resume new uploads goes
/// on from there. Kept over a restart and sits beside Pause all.
/// </summary>
public class PauseNewTests
{
    private static ScannedVideo Video(string name) =>
        new(Path.Combine(Path.GetTempPath(), name), 10, 0, "video/mp4", Array.Empty<CaptionFile>(), null, null, null, new ImportMetadata { FallbackTitle = name }, Array.Empty<ScanNote>());

    /// <summary>
    /// Models the real queue: Hash finishes fast (Parallel = 2) ahead of Encode (Parallel = 1) and Upload (Parallel = 3).
    /// Encode and Upload wait on per-file gates; ServerEncodes items skip Encode immediately just like EncodeStep.
    /// </summary>
    private sealed class Rig : IDisposable
    {
        public readonly string Path = System.IO.Path.Combine(Temp.Folder(), "queue.json");
        public readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
        public readonly Dictionary<string, TaskCompletionSource> HashGates = new();
        public readonly Dictionary<string, TaskCompletionSource> EncodeGates = new();
        public readonly Dictionary<string, TaskCompletionSource> UploadGates = new();
        public bool GateHash;
        public bool GateUpload;
        public ScriptedStep Hash = null!;
        public ScriptedStep Encode = null!;
        public ScriptedStep Upload = null!;
        public ImportQueue Queue;

        public Rig(bool gateHash = false, bool gateUpload = false)
        {
            GateHash = gateHash;
            GateUpload = gateUpload;
            Queue = Open();
        }

        private static Task WaitGate(Dictionary<string, TaskCompletionSource> gates, string name, CancellationToken ct)
        {
            TaskCompletionSource gate;
            lock (gates)
            {
                if (!gates.TryGetValue(name, out gate!)) gates[name] = gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            return gate.Task.WaitAsync(ct);
        }

        public ImportQueue Open()
        {
            Hash = new ScriptedStep(ImportStepKind.Hash, async (item, _, ct) =>
            {
                if (GateHash) await WaitGate(HashGates, item.Video.FileName, ct);
                return StepResult.Done;
            });
            Encode = new ScriptedStep(ImportStepKind.Encode, async (item, _, ct) =>
            {
                if (item.ServerEncodes) return StepResult.Skipped;
                await WaitGate(EncodeGates, item.Video.FileName, ct);
                return StepResult.Done;
            });
            Upload = new ScriptedStep(ImportStepKind.Upload, async (item, _, ct) =>
            {
                if (GateUpload) await WaitGate(UploadGates, item.Video.FileName, ct);
                return StepResult.Done;
            });
            return new ImportQueue(Path, ImportQueueTests.All(Hash, Encode, Upload));
        }

        public QueueItem File(string name, int order = 0, bool serverEncodes = false) =>
            QueueItem.For(Video(name), "b1", "ch1", Now.AddSeconds(order), serverEncodes: serverEncodes);

        public void Release(Dictionary<string, TaskCompletionSource> gates, string name)
        {
            lock (gates)
            {
                if (!gates.TryGetValue(name, out var gate)) gates[name] = gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                gate.TrySetResult();
            }
        }

        public void ReleaseEncode(params string[] names)
        {
            foreach (var name in names) Release(EncodeGates, name);
        }

        public void ReleaseUpload(params string[] names)
        {
            foreach (var name in names) Release(UploadGates, name);
        }

        public void ReleaseHash(params string[] names)
        {
            foreach (var name in names) Release(HashGates, name);
        }

        public Task Until(Func<bool> done) => Temp.WaitUntil(() =>
        {
            Queue.Pump();
            return done();
        });

        public void Dispose() => Queue.Dispose();
    }

    private static void AssertHeld(QueueItem item)
    {
        Assert.Equal(ItemPhase.Held, item.Phase);
        Assert.False(item.Started);
        // Held is no failure and no pause: the row offers Pause and nothing else
        Assert.Equal((true, false, false), (item.CanPause, item.CanResume, item.CanRetry));
        Assert.All(item.Steps.Where(s => s.Kind != ImportStepKind.Hash && !(s.Kind == ImportStepKind.Encode && s.Status == StepStatus.Skipped)),
            s => Assert.Equal(0, s.Attempts));
    }

    [Fact]
    public async Task Already_hashed_files_wait_before_encoding_and_running_encode_finishes()
    {
        using var rig = new Rig();
        var (a, b, c) = (rig.File("a.mp4", 0), rig.File("b.mp4", 1), rig.File("c.mp4", 2));
        rig.Queue.Add(new[] { a, b, c });
        // Real-world state: Hash raced ahead on b and c while a is encoding
        await rig.Until(() => rig.Encode.Running == 1
            && b.Steps.Single(s => s.Kind == ImportStepKind.Hash).Status == StepStatus.Done
            && c.Steps.Single(s => s.Kind == ImportStepKind.Hash).Status == StepStatus.Done);
        Assert.Equal(ItemPhase.Running, a.Phase);

        rig.Queue.PauseNew();
        rig.Queue.PauseNew();
        Assert.True(rig.Queue.NewPaused);
        // The running encode is not stopped; b and c are already hashed yet held before Encode
        Assert.Equal(ItemPhase.Running, a.Phase);
        AssertHeld(b);
        AssertHeld(c);
        Assert.Equal(3, rig.Queue.Count);

        // a finishes every remaining step; b and c never start Encode or Upload
        rig.ReleaseEncode("a.mp4");
        await rig.Until(() => a.Phase == ItemPhase.Done);
        Assert.Equal(0, rig.Queue.Pump());
        Assert.Equal(1, rig.Encode.Runs);
        Assert.Equal(1, rig.Upload.Runs);
        AssertHeld(b);
        AssertHeld(c);

        rig.Queue.ResumeNew();
        rig.Queue.ResumeNew();
        Assert.False(rig.Queue.NewPaused);
        Assert.Equal(ItemPhase.Waiting, c.Phase);
        rig.ReleaseEncode("b.mp4", "c.mp4");
        await rig.Until(() => b.Phase == ItemPhase.Done && c.Phase == ItemPhase.Done);
        Assert.True(rig.Queue.LogLines(b).First(l => l.Code == "started" && l.Args is ["Encode", ..]).At
            <= rig.Queue.LogLines(c).First(l => l.Code == "started" && l.Args is ["Encode", ..]).At);
    }

    [Fact]
    public async Task Server_encode_files_that_already_hashed_and_skipped_encode_wait_before_uploading()
    {
        using var rig = new Rig(gateUpload: true);
        rig.Queue.SetParallel(ImportStepKind.Upload, 1);
        var (a, b, c) = (rig.File("a.mp4", 0, serverEncodes: true), rig.File("b.mp4", 1, serverEncodes: true), rig.File("c.mp4", 2, serverEncodes: true));
        rig.Queue.Add(new[] { a, b, c });
        // Hash and server-encode skip both race ahead on b and c while a is uploading
        await rig.Until(() => rig.Upload.Running == 1
            && b.Steps.Single(s => s.Kind == ImportStepKind.Encode).Status == StepStatus.Skipped
            && c.Steps.Single(s => s.Kind == ImportStepKind.Encode).Status == StepStatus.Skipped);

        rig.Queue.PauseNew();
        Assert.Equal(ItemPhase.Running, a.Phase);
        AssertHeld(b);
        AssertHeld(c);

        rig.ReleaseUpload("a.mp4");
        await rig.Until(() => a.Phase == ItemPhase.Done);
        Assert.Equal(0, rig.Queue.Pump());
        Assert.Equal(1, rig.Upload.Runs);
        AssertHeld(b);
        AssertHeld(c);

        rig.Queue.ResumeNew();
        rig.ReleaseUpload("b.mp4", "c.mp4");
        await rig.Until(() => b.Phase == ItemPhase.Done && c.Phase == ItemPhase.Done);
    }

    [Fact]
    public async Task A_file_mid_hash_finishes_hashing_and_then_holds_before_encode()
    {
        using var rig = new Rig(gateHash: true);
        rig.Queue.SetParallel(ImportStepKind.Hash, 1);
        var (a, b) = (rig.File("a.mp4", 0), rig.File("b.mp4", 1));
        rig.Queue.Add(new[] { a, b });
        await rig.Until(() => rig.Hash.Running == 1);

        rig.Queue.PauseNew();
        // Hash finishes without being cancelled, then holds before Encode/Upload
        Assert.Equal(ItemPhase.Running, a.Phase);
        AssertHeld(b);

        rig.ReleaseHash("a.mp4");
        await rig.Until(() => !rig.Queue.HasRunningSteps);
        Assert.Equal(0, rig.Queue.Pump());
        Assert.Equal(0, rig.Encode.Runs);
        Assert.Equal(0, rig.Upload.Runs);
        AssertHeld(a);
        AssertHeld(b);
    }

    [Fact]
    public async Task A_file_between_encode_and_upload_has_started_while_a_hashed_file_holds()
    {
        using var rig = new Rig();
        var encoded = rig.File("a.mp4", 0);
        encoded.Steps.Single(s => s.Kind == ImportStepKind.Hash).Status = StepStatus.Done;
        encoded.Steps.Single(s => s.Kind == ImportStepKind.Encode).Status = StepStatus.Done;
        var hashedOnly = rig.File("b.mp4", 1);
        hashedOnly.Steps.Single(s => s.Kind == ImportStepKind.Hash).Status = StepStatus.Done;
        var fresh = rig.File("c.mp4", 2);

        rig.Queue.PauseNew();
        rig.Queue.Add(new[] { encoded, hashedOnly, fresh });

        Assert.True(encoded.Started);
        Assert.Equal(ItemPhase.Waiting, encoded.Phase);
        AssertHeld(hashedOnly);
        AssertHeld(fresh);

        await rig.Until(() => encoded.Phase == ItemPhase.Done);
        AssertHeld(hashedOnly);
        AssertHeld(fresh);
        Assert.Equal(0, rig.Encode.Runs);
    }

    [Fact]
    public async Task Files_added_while_it_is_on_wait_and_nothing_starts()
    {
        using var rig = new Rig();
        rig.Queue.PauseNew();
        var added = rig.File("a.mp4");
        rig.Queue.Add(new[] { added });
        AssertHeld(added);
        Assert.Equal(0, rig.Queue.Pump());
        Assert.Equal(0, QuitGuard.ActiveFiles(rig.Queue.Items));

        rig.Queue.ResumeNew();
        rig.ReleaseEncode("a.mp4");
        await rig.Until(() => added.Phase == ItemPhase.Done);
    }

    [Fact]
    public async Task It_is_kept_over_a_restart_and_repairs_legacy_began_on_hashed_items()
    {
        var rig = new Rig();
        var (a, b, legacy) = (rig.File("a.mp4", 0), rig.File("b.mp4", 1), rig.File("legacy.mp4", 2));
        // Simulate a file saved by an older version that set Began = true during Hash
        legacy.Steps.Single(s => s.Kind == ImportStepKind.Hash).Status = StepStatus.Done;
        legacy.Began = true;
        rig.Queue.Add(new[] { a, b });
        await rig.Until(() => rig.Encode.Running == 1
            && b.Steps.Single(s => s.Kind == ImportStepKind.Hash).Status == StepStatus.Done);
        rig.Queue.PauseNew();
        rig.Queue.Add(new[] { legacy });
        // Quit in the middle of a's encode
        Assert.True(await rig.Queue.StopAsync());
        rig.Queue.Dispose();

        rig.Queue = rig.Open();
        using var _ = rig;
        Assert.True(rig.Queue.NewPaused);
        var restored = rig.Queue.Items;
        Assert.Equal(3, restored.Count);
        // a had started encoding before quit so it resumes; b and legacy only hashed so both hold
        Assert.Equal(ItemPhase.Waiting, restored[0].Phase);
        AssertHeld(restored[1]);
        AssertHeld(restored[2]);
        rig.ReleaseEncode("a.mp4");
        await rig.Until(() => restored[0].Phase == ItemPhase.Done);
        AssertHeld(restored[1]);
        AssertHeld(restored[2]);

        rig.Queue.ResumeNew();
        rig.Queue.Dispose();
        rig.Queue = rig.Open();
        Assert.False(rig.Queue.NewPaused);
        Assert.Equal(ItemPhase.Waiting, rig.Queue.Items[1].Phase);
        Assert.Equal(ItemPhase.Waiting, rig.Queue.Items[2].Phase);
        rig.ReleaseEncode("b.mp4", "legacy.mp4");
        await rig.Until(() => rig.Queue.Items[1].Phase == ItemPhase.Done && rig.Queue.Items[2].Phase == ItemPhase.Done);
    }

    [Fact]
    public async Task Pause_all_and_resume_all_leave_it_on()
    {
        using var rig = new Rig();
        var (a, b) = (rig.File("a.mp4", 0), rig.File("b.mp4", 1));
        rig.Queue.Add(new[] { a, b });
        await rig.Until(() => rig.Encode.Running == 1
            && b.Steps.Single(s => s.Kind == ImportStepKind.Hash).Status == StepStatus.Done);
        rig.Queue.PauseNew();
        rig.Queue.PauseAll();
        // Pause all stops what runs; the held file reads paused like the rest
        Assert.Equal((ItemPhase.Paused, ItemPhase.Paused), (a.Phase, b.Phase));
        await Temp.WaitUntil(() => rig.Encode.Running == 0 && !rig.Queue.HasRunningSteps);

        rig.Queue.ResumeAll();
        Assert.True(rig.Queue.NewPaused);
        // a had started encoding: it goes on; b only hashed: it waits for Resume new uploads
        Assert.Equal(ItemPhase.Waiting, a.Phase);
        AssertHeld(b);
        rig.ReleaseEncode("a.mp4");
        await rig.Until(() => a.Phase == ItemPhase.Done);
        AssertHeld(b);

        // One file's pause and resume bring it back to held
        rig.Queue.Pause(b.Id);
        Assert.Equal(ItemPhase.Paused, b.Phase);
        rig.Queue.Resume(b.Id);
        AssertHeld(b);
        Assert.Equal(0, rig.Queue.Pump());
    }

    [Fact]
    public void Held_files_are_not_active_for_the_quit_question()
    {
        using var rig = new Rig();
        rig.Queue.Add(new[] { rig.File("a.mp4", 0), rig.File("b.mp4", 1) });
        Assert.Equal(2, QuitGuard.ActiveFiles(rig.Queue.Items));
        rig.Queue.PauseNew();
        Assert.Equal(0, QuitGuard.ActiveFiles(rig.Queue.Items));
        rig.Queue.ResumeNew();
        Assert.Equal(2, QuitGuard.ActiveFiles(rig.Queue.Items));
    }

    [Fact]
    public void Removing_every_file_leaves_it_on_for_the_next_ones()
    {
        using var rig = new Rig();
        rig.Queue.Add(new[] { rig.File("a.mp4") });
        rig.Queue.PauseNew();
        rig.Queue.RemoveAll();
        Assert.True(rig.Queue.NewPaused);
        var next = rig.File("b.mp4");
        rig.Queue.Add(new[] { next });
        AssertHeld(next);
    }
}
