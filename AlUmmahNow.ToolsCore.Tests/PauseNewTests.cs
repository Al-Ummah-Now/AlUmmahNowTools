using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>
/// Pause new uploads: files whose actual upload (or post-upload work) already started finish to the end;
/// every file that has not started uploading yet is held — including stopping a running Hash or Encode —
/// until Resume new uploads. Kept over a restart and sits beside Pause all.
/// </summary>
public class PauseNewTests
{
    private static ScannedVideo Video(string name) =>
        new(Path.Combine(Path.GetTempPath(), name), 10, 0, "video/mp4", Array.Empty<CaptionFile>(), null, null, null, new ImportMetadata { FallbackTitle = name }, Array.Empty<ScanNote>());

    /// <summary>
    /// Models the real queue: Hash (Parallel = 2), Encode (Parallel = 1), and Upload (Parallel = 3).
    /// Any step can be gated per file; ServerEncodes items skip Encode immediately just like EncodeStep.
    /// </summary>
    internal sealed class Rig : IDisposable
    {
        public readonly string Path = System.IO.Path.Combine(Temp.Folder(), "queue.json");
        public readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
        public readonly Dictionary<string, TaskCompletionSource> HashGates = new();
        public readonly Dictionary<string, TaskCompletionSource> EncodeGates = new();
        public readonly Dictionary<string, TaskCompletionSource> UploadGates = new();
        public bool GateHash;
        public bool GateEncode;
        public bool GateUpload;
        public ScriptedStep Hash = null!;
        public ScriptedStep Encode = null!;
        public ScriptedStep Upload = null!;
        public ImportQueue Queue;

        public Rig(bool gateHash = false, bool gateEncode = false, bool gateUpload = true)
        {
            GateHash = gateHash;
            GateEncode = gateEncode;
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
                if (GateEncode) await WaitGate(EncodeGates, item.Video.FileName, ct);
                return StepResult.Done;
            });
            Upload = new ScriptedStep(ImportStepKind.Upload, async (item, _, ct) =>
            {
                if (GateUpload) await WaitGate(UploadGates, item.Video.FileName, ct);
                return StepResult.Done;
            });
            return new ImportQueue(Path, ImportQueueTests.All(Hash, Encode, Upload));
        }

        public QueueItem File(string name, int order = 0, bool serverEncodes = false, string channel = "ch1", string? pair = null)
        {
            var item = QueueItem.For(Video(name), "b1", channel, Now.AddSeconds(order), serverEncodes: serverEncodes);
            item.PairId = pair;
            return item;
        }

        public void Release(Dictionary<string, TaskCompletionSource> gates, string name)
        {
            lock (gates)
            {
                if (!gates.TryGetValue(name, out var gate)) gates[name] = gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                gate.TrySetResult();
            }
        }

        public void ReleaseHash(params string[] names)
        {
            foreach (var name in names) Release(HashGates, name);
        }

        public void ReleaseEncode(params string[] names)
        {
            foreach (var name in names) Release(EncodeGates, name);
        }

        public void ReleaseUpload(params string[] names)
        {
            foreach (var name in names) Release(UploadGates, name);
        }

        public Task Until(Func<bool> done) => Temp.WaitUntil(() =>
        {
            Queue.Pump();
            return done();
        });

        public void Dispose() => Queue.Dispose();
    }

    internal static void AssertHeld(QueueItem item)
    {
        Assert.Equal(ItemPhase.Held, item.Phase);
        Assert.False(item.Started);
        // Held is no failure and no pause: the row offers Pause and nothing else
        Assert.Equal((true, false, false), (item.CanPause, item.CanResume, item.CanRetry));
        Assert.All(item.Steps.Where(s => s.Kind is not (ImportStepKind.Hash or ImportStepKind.Encode)),
            s => Assert.Equal(0, s.Attempts));
    }

    [Fact]
    public async Task Running_upload_finishes_while_running_encode_and_hashed_files_pause_and_hold()
    {
        using var rig = new Rig(gateEncode: true, gateUpload: true);
        rig.Queue.SetParallel(ImportStepKind.Upload, 1);
        var (uploading, encoding, hashed) = (rig.File("a.mp4", 0), rig.File("b.mp4", 1), rig.File("c.mp4", 2));
        // a finishes encode and enters Upload; b is actively encoding; c finished Hash and waits for Encode
        rig.ReleaseEncode("a.mp4");
        rig.Queue.Add(new[] { uploading, encoding, hashed });
        await rig.Until(() => rig.Upload.Running == 1
            && rig.Encode.Running == 1
            && hashed.Steps.Single(s => s.Kind == ImportStepKind.Hash).Status == StepStatus.Done);
        Assert.Equal(ItemPhase.Running, uploading.Phase);
        Assert.Equal(ItemPhase.Running, encoding.Phase);

        rig.Queue.PauseNew();
        rig.Queue.PauseNew();
        Assert.True(rig.Queue.NewPaused);
        // Running Upload is untouched; running Encode is cancelled immediately; hashed item is held
        Assert.Equal(ItemPhase.Running, uploading.Phase);
        AssertHeld(encoding);
        AssertHeld(hashed);
        await Temp.WaitUntil(() => rig.Encode.Running == 0);
        // The step stops running a moment before the queue records it
        await Temp.WaitUntil(() => encoding.Steps.Single(s => s.Kind == ImportStepKind.Encode).Status != StepStatus.Running);
        Assert.Equal(StepStatus.Pending, encoding.Steps.Single(s => s.Kind == ImportStepKind.Encode).Status);
        Assert.Equal(0, encoding.Steps.Single(s => s.Kind == ImportStepKind.Encode).Attempts);
        Assert.Equal(3, rig.Queue.Count);

        // a finishes Upload and every remaining step; b and c stay held and never start Encode or Upload
        rig.ReleaseUpload("a.mp4");
        await rig.Until(() => uploading.Phase == ItemPhase.Done);
        Assert.Equal(0, rig.Queue.Pump());
        Assert.Equal(1, rig.Upload.Runs);
        AssertHeld(encoding);
        AssertHeld(hashed);

        // Resume new uploads: b and c encode and upload in queue order
        rig.Queue.ResumeNew();
        rig.Queue.ResumeNew();
        Assert.False(rig.Queue.NewPaused);
        Assert.Equal(ItemPhase.Waiting, hashed.Phase);
        rig.ReleaseEncode("b.mp4", "c.mp4");
        rig.ReleaseUpload("b.mp4", "c.mp4");
        await rig.Until(() => encoding.Phase == ItemPhase.Done && hashed.Phase == ItemPhase.Done);
        Assert.True(rig.Queue.LogLines(encoding).First(l => l.Code == "started" && l.Args is ["Upload", ..]).At
            <= rig.Queue.LogLines(hashed).First(l => l.Code == "started" && l.Args is ["Upload", ..]).At);
    }

    [Fact]
    public async Task Running_hash_is_stopped_and_held_when_pause_new_uploads_is_pressed()
    {
        using var rig = new Rig(gateHash: true, gateEncode: false, gateUpload: true);
        rig.Queue.SetParallel(ImportStepKind.Hash, 1);
        var (a, b) = (rig.File("a.mp4", 0), rig.File("b.mp4", 1));
        rig.Queue.Add(new[] { a, b });
        await rig.Until(() => rig.Hash.Running == 1);

        rig.Queue.PauseNew();
        AssertHeld(a);
        AssertHeld(b);
        await Temp.WaitUntil(() => rig.Hash.Running == 0 && !rig.Queue.HasRunningSteps);
        Assert.Equal(0, rig.Queue.Pump());
        Assert.Equal(0, rig.Encode.Runs);
        Assert.Equal(0, rig.Upload.Runs);
    }

    [Fact]
    public async Task Already_encoded_file_that_has_not_started_uploading_is_held_before_upload()
    {
        using var rig = new Rig(gateEncode: false, gateUpload: true);
        var uploaded = rig.File("a.mp4", 0);
        uploaded.Steps.Single(s => s.Kind == ImportStepKind.Hash).Status = StepStatus.Done;
        uploaded.Steps.Single(s => s.Kind == ImportStepKind.Encode).Status = StepStatus.Done;
        uploaded.Steps.Single(s => s.Kind == ImportStepKind.Upload).Status = StepStatus.Done;

        var encodedOnly = rig.File("b.mp4", 1);
        encodedOnly.Steps.Single(s => s.Kind == ImportStepKind.Hash).Status = StepStatus.Done;
        encodedOnly.Steps.Single(s => s.Kind == ImportStepKind.Encode).Status = StepStatus.Done;

        var serverEncodeSkipped = rig.File("c.mp4", 2, serverEncodes: true);
        serverEncodeSkipped.Steps.Single(s => s.Kind == ImportStepKind.Hash).Status = StepStatus.Done;
        serverEncodeSkipped.Steps.Single(s => s.Kind == ImportStepKind.Encode).Status = StepStatus.Skipped;
        serverEncodeSkipped.Steps.Single(s => s.Kind == ImportStepKind.Encode).Attempts = 1;

        rig.Queue.PauseNew();
        rig.Queue.Add(new[] { uploaded, encodedOnly, serverEncodeSkipped });

        Assert.True(uploaded.Started);
        Assert.Equal(ItemPhase.Waiting, uploaded.Phase);
        AssertHeld(encodedOnly);
        AssertHeld(serverEncodeSkipped);

        await rig.Until(() => uploaded.Phase == ItemPhase.Done);
        Assert.Equal(0, rig.Queue.Pump());
        Assert.Equal(0, rig.Upload.Runs);
        AssertHeld(encodedOnly);
        AssertHeld(serverEncodeSkipped);

        // Resuming starts Upload straight away on b without re-encoding it
        rig.Queue.ResumeNew();
        rig.ReleaseUpload("b.mp4", "c.mp4");
        await rig.Until(() => encodedOnly.Phase == ItemPhase.Done && serverEncodeSkipped.Phase == ItemPhase.Done);
        Assert.Equal(0, rig.Encode.Runs);
    }

    [Fact]
    public async Task Server_encode_files_that_already_hashed_and_skipped_encode_wait_before_uploading()
    {
        using var rig = new Rig(gateUpload: true);
        rig.Queue.SetParallel(ImportStepKind.Upload, 1);
        var (a, b, c) = (rig.File("a.mp4", 0, serverEncodes: true), rig.File("b.mp4", 1, serverEncodes: true), rig.File("c.mp4", 2, serverEncodes: true));
        rig.Queue.Add(new[] { a, b, c });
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
    public async Task Files_added_while_it_is_on_wait_and_nothing_starts()
    {
        using var rig = new Rig(gateUpload: true);
        rig.Queue.PauseNew();
        var added = rig.File("a.mp4");
        rig.Queue.Add(new[] { added });
        AssertHeld(added);
        Assert.Equal(0, rig.Queue.Pump());
        Assert.Equal(0, QuitGuard.ActiveFiles(rig.Queue.Items));

        rig.Queue.ResumeNew();
        rig.ReleaseUpload("a.mp4");
        await rig.Until(() => added.Phase == ItemPhase.Done);
    }

    [Fact]
    public async Task It_is_kept_over_a_restart_and_repairs_legacy_began_on_non_uploaded_items()
    {
        var rig = new Rig(gateEncode: true, gateUpload: true);
        rig.Queue.SetParallel(ImportStepKind.Upload, 1);
        var (a, b, legacyHashed, legacyEncoded) = (rig.File("a.mp4", 0), rig.File("b.mp4", 1), rig.File("legacy-hash.mp4", 2), rig.File("legacy-enc.mp4", 3));
        // Simulate files saved by v2026.12.20.2 that set Began = true during Hash or Encode
        legacyHashed.Steps.Single(s => s.Kind == ImportStepKind.Hash).Status = StepStatus.Done;
        legacyHashed.Began = true;
        legacyEncoded.Steps.Single(s => s.Kind == ImportStepKind.Hash).Status = StepStatus.Done;
        legacyEncoded.Steps.Single(s => s.Kind == ImportStepKind.Encode).Status = StepStatus.Done;
        legacyEncoded.Began = true;

        rig.ReleaseEncode("a.mp4");
        rig.Queue.Add(new[] { a, b });
        await rig.Until(() => rig.Upload.Running == 1 && rig.Encode.Running == 1);
        rig.Queue.PauseNew();
        await Temp.WaitUntil(() => rig.Encode.Running == 0);
        rig.Queue.Add(new[] { legacyHashed, legacyEncoded });
        // Quit in the middle of a's upload
        Assert.True(await rig.Queue.StopAsync());
        rig.Queue.Dispose();

        rig.Queue = rig.Open();
        using var _ = rig;
        Assert.True(rig.Queue.NewPaused);
        var restored = rig.Queue.Items;
        Assert.Equal(4, restored.Count);
        // a had started uploading before quit so it resumes; b, legacyHashed, and legacyEncoded all hold
        Assert.Equal(ItemPhase.Waiting, restored[0].Phase);
        AssertHeld(restored[1]);
        AssertHeld(restored[2]);
        AssertHeld(restored[3]);
        rig.ReleaseUpload("a.mp4");
        await rig.Until(() => restored[0].Phase == ItemPhase.Done);
        AssertHeld(restored[1]);
        AssertHeld(restored[2]);
        AssertHeld(restored[3]);

        rig.Queue.ResumeNew();
        rig.Queue.Dispose();
        rig.Queue = rig.Open();
        Assert.False(rig.Queue.NewPaused);
        rig.ReleaseEncode("b.mp4", "legacy-hash.mp4");
        rig.ReleaseUpload("b.mp4", "legacy-hash.mp4", "legacy-enc.mp4");
        await rig.Until(() => rig.Queue.Items.All(i => i.Phase == ItemPhase.Done));
    }

    [Fact]
    public async Task Pause_all_and_resume_all_leave_it_on()
    {
        using var rig = new Rig(gateEncode: true, gateUpload: true);
        rig.Queue.SetParallel(ImportStepKind.Upload, 1);
        var (a, b) = (rig.File("a.mp4", 0), rig.File("b.mp4", 1));
        rig.ReleaseEncode("a.mp4");
        rig.Queue.Add(new[] { a, b });
        await rig.Until(() => rig.Upload.Running == 1 && rig.Encode.Running == 1);
        rig.Queue.PauseNew();
        await Temp.WaitUntil(() => rig.Encode.Running == 0);
        rig.Queue.PauseAll();
        // Pause all stops what runs; the held file reads paused like the rest
        Assert.Equal((ItemPhase.Paused, ItemPhase.Paused), (a.Phase, b.Phase));
        await Temp.WaitUntil(() => rig.Upload.Running == 0 && !rig.Queue.HasRunningSteps);

        rig.Queue.ResumeAll();
        Assert.True(rig.Queue.NewPaused);
        // a had started uploading: it goes on; b had not: it waits for Resume new uploads
        Assert.Equal(ItemPhase.Waiting, a.Phase);
        AssertHeld(b);
        rig.ReleaseUpload("a.mp4");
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
