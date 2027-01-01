using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.ToolsCore.Import.Sources;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>Channel folders with real files, the real queue, hash and upload steps, and a site in memory.</summary>
public partial class FolderPairsTests
{
    private const string Channel = "ch1";

    /// <summary>admin-api's import and the upload proxy: one video per file and channel.</summary>
    private sealed class Site : HttpMessageHandler
    {
        public sealed class Item
        {
            public string Id = "", Channel = "", Sha = "", Name = "", Video = "", State = "initiated", Is = "there";
            public long Size;
            /// <summary>The list of all videos knows neither its size nor its name</summary>
            public bool Bare;
            public JsonNode? Body;
        }

        /// <summary>A video that was not imported: from the site's own upload page, or from long ago</summary>
        public sealed class Web
        {
            public string Id = "", Channel = FolderPairsTests.Channel, Is = "there";
            public long? Size;
            public string? Name, Sha, Edges, Title;
            public double? Seconds;
            /// <summary>What the site finds when it reads the original; null: it has none</summary>
            public string? Original;
        }

        private readonly object _gate = new();
        public readonly List<Web> Webs = new();
        /// <summary>The site is from before the list of all videos</summary>
        public bool NoVideos;
        /// <summary>How the site answers that list instead</summary>
        public (HttpStatusCode Status, string Code)? RefuseVideos;
        /// <summary>So many times it says that it still works on the hashes</summary>
        public int HashesTake = 1;
        public readonly List<(string Item, string Sha, string Edges)> Told = new();
        public int Lists => Calls.Count(c => c.Path.EndsWith("/videos", StringComparison.Ordinal));
        private readonly Dictionary<string, string> _batches = new();
        private readonly Dictionary<string, (string Video, long Length, MemoryStream Data)> _uploads = new();
        private int _next;
        public readonly List<Item> Items = new();
        /// <summary>Every upload that was opened as a new video</summary>
        public readonly List<string> Made = new();
        public readonly ConcurrentQueue<(string Method, string Path, string Body)> Calls = new();
        public bool Old;
        /// <summary>Refuse uploads alone</summary>
        public (HttpStatusCode Status, string Code)? RefuseItems;
        public HashSet<string> GoneChannels = new();
        public bool RefuseCaptions;
        /// <summary>Refuse captions, thumbnails and original dates</summary>
        public bool RefuseSides;
        /// <summary>Refuse what goes with an upload, from this request on</summary>
        public int AttachesTaken = int.MaxValue;
        /// <summary>The dates that went with an upload and were taken</summary>
        public readonly List<string?> Attached = new();
        public int Sides => Calls.Count(c => c.Path.EndsWith("/existing-sidecar", StringComparison.Ordinal));
        /// <summary>How the site answers an original date; null: it takes it</summary>
        public Func<string, HttpStatusCode?>? DateAnswer;
        /// <summary>As the site does: the first original date it gets stays</summary>
        private readonly Dictionary<string, string> _dated = new();
        public List<(string Item, string Date)> Dates => Calls.Where(c => c.Path.EndsWith("/existing-sidecar", StringComparison.Ordinal) && c.Body.Contains("publishAt"))
            .Select(c => (c.Path.Split('/')[5], JsonNode.Parse(c.Body)!["publishAt"]!.GetValue<string>())).ToList();

        public Item Has(string channel, string file, string video = "there", string? sha = null)
        {
            var item = new Item { Id = "item-" + ++_next, Channel = channel, Sha = sha ?? Temp.Sha(file), Name = Path.GetFileName(file), Size = new FileInfo(file).Length, Video = "vid-" + _next, State = "uploaded", Is = video };
            Items.Add(item);
            return item;
        }

        /// <summary>The same file, uploaded on the site itself</summary>
        public Web HasWeb(string file, string? name = null)
        {
            var web = new Web { Id = "web-" + ++_next, Size = new FileInfo(file).Length, Name = name ?? Path.GetFileName(file) };
            Webs.Add(web);
            return web;
        }

        public Item? Of(string file, string channel = Channel) => Items.Find(i => i.Channel == channel && i.Sha == Temp.Sha(file));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            lock (_gate) return Answer(request, body);
        }

        private static HttpResponseMessage Ok(object result) => FakeHandler.Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { success = true, result }));
        private static HttpResponseMessage No(HttpStatusCode status, string code, object? item = null) =>
            FakeHandler.Json(status, JsonSerializer.Serialize(new { success = false, code, error = "Refused", item }));
        private static object View(Item i) => new { id = i.Id, batchId = "b", videoId = i.Video, state = i.State, error = (string?)null };

        private HttpResponseMessage Answer(HttpRequestMessage request, byte[] body)
        {
            var path = request.RequestUri!.AbsolutePath;
            var method = request.Method.Method;
            var parts = path.Split('/');
            Calls.Enqueue((method, path, method == "PATCH" ? "" : System.Text.Encoding.UTF8.GetString(body)));
            if (path.StartsWith("/api/admin/import/channels/", StringComparison.Ordinal))
            {
                if (Old || NoVideos && !path.EndsWith("/files", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("404 Not Found") };
                if (path.EndsWith("/edge-hashes", StringComparison.Ordinal))
                {
                    var asked = JsonNode.Parse(body)!["videoIds"]!.AsArray().Select(v => v!.GetValue<string>()).ToList();
                    var ready = HashesTake-- <= 0;
                    return Ok(new { videos = asked.Select(id => Webs.Find(w => w.Id == id && w.Channel == parts[5])?.Original is { } hash
                        ? ready ? new { videoId = id, state = "known", edgeHash = (string?)hash } : new { videoId = id, state = "pending", edgeHash = (string?)null }
                        : new { videoId = id, state = "none", edgeHash = (string?)null }) });
                }
                var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
                var after = query["after"] ?? "";
                var limit = int.Parse(query["limit"]!);
                if (path.EndsWith("/videos", StringComparison.Ordinal))
                {
                    if (RefuseVideos is { } refused) return No(refused.Status, refused.Code);
                    var videos = Items.Where(i => i.Channel == parts[5] && i.Is != "deleted" && i.Video.Length > 0).Select(i => new Web { Id = i.Video, Is = i.State == "uploaded" ? i.Is : "unfinished", Size = i.Bare ? null : i.Size, Name = i.Bare ? null : i.Name })
                        .Concat(Webs.Where(w => w.Channel == parts[5])).Where(w => string.CompareOrdinal(w.Id, after) > 0).OrderBy(w => w.Id, StringComparer.Ordinal).ToList();
                    var some = videos.Take(limit).ToList();
                    return Ok(new
                    {
                        videos = some.Select(w => w.Is == "unknown" ? new { videoId = w.Id, video = w.Is } : (object)new
                        {
                            videoId = w.Id, video = w.Is, fileSize = w.Size, fileName = w.Name, sha256 = w.Sha, edgeHash = w.Edges, durationSeconds = w.Seconds, title = w.Size is null ? w.Title : null,
                            hasOriginal = w.Original is not null,
                        }),
                        next = videos.Count > limit ? some[^1].Id : null,
                    });
                }
                var all = Items.Where(i => i.Channel == parts[5] && string.CompareOrdinal(i.Sha, after) > 0).OrderBy(i => i.Sha, StringComparer.Ordinal).ToList();
                var page = all.Take(limit).ToList();
                return Ok(new
                {
                    files = page.Select(i => new { sha256 = i.Sha, fileName = i.Name, fileSize = i.Size, itemId = i.Id, videoId = i.Video, video = i.State == "uploaded" ? i.Is : "unfinished" }),
                    next = all.Count > limit ? page[^1].Sha : null,
                });
            }
            if (path == "/api/admin/import/batches")
            {
                var channel = JsonNode.Parse(body)!["channelId"]!.GetValue<string>();
                if (GoneChannels.Contains(channel)) return No(HttpStatusCode.NotFound, "channel_not_found");
                var id = "batch-" + ++_next;
                _batches[id] = channel;
                return Ok(new { batch = new { id, channelId = channel, name = "x" } });
            }
            if (path.EndsWith("/items", StringComparison.Ordinal))
            {
                if (RefuseItems is { } items) return No(items.Status, items.Code);
                var b = JsonNode.Parse(body)!;
                var channel = _batches[parts[5]];
                if (GoneChannels.Contains(channel)) return No(HttpStatusCode.NotFound, "channel_not_found");
                var sha = b["sha256"]!.GetValue<string>();
                var item = Items.Find(i => i.Channel == channel && i.Sha == sha);
                if (item is { State: "uploaded" })
                {
                    if (item.Is == "there") return No(HttpStatusCode.Conflict, "already_imported", View(item));
                    if (item.Is == "deleted" && !Old && b["ifDeleted"]?.GetValue<string>() == "refuse") return No(HttpStatusCode.Conflict, "video_deleted", View(item));
                }
                if (item is null) Items.Add(item = new Item { Id = "item-" + ++_next, Channel = channel, Sha = sha });
                var reused = item is { State: "initiated", Video.Length: > 0 };
                if (!reused)
                {
                    item.Video = "vid-" + ++_next;
                    Made.Add(b["fileName"]!.GetValue<string>());
                }
                (item.Name, item.Size, item.State, item.Is, item.Body) = (b["fileName"]!.GetValue<string>(), b["fileSize"]!.GetValue<long>(), "initiated", "there", b);
                var upload = _uploads.FirstOrDefault(u => u.Value.Video == item.Video).Key;
                return Ok(new { item = View(item), upload = new { videoId = item.Video, tusSessionId = "sess", tusUploadId = upload, chunkSize = 100_000, resumable = true, reused } });
            }
            if (path.EndsWith("/edge-hash", StringComparison.Ordinal))
            {
                var b = JsonNode.Parse(body)!;
                Told.Add((parts[5], b["sha256"]!.GetValue<string>(), b["edgeHash"]!.GetValue<string>()));
                return Ok(new { });
            }
            if (path.EndsWith("/uploaded", StringComparison.Ordinal))
            {
                var item = Items.Find(i => i.Id == parts[5])!;
                item.State = "uploaded";
                return Ok(new { item = View(item) });
            }
            if (path.EndsWith("/sidecars", StringComparison.Ordinal))
            {
                if (Attached.Count >= AttachesTaken) return No(HttpStatusCode.UnprocessableEntity, "refused");
                Attached.Add(JsonNode.Parse(body)!["publishAt"]?.GetValue<string>());
                return Ok(new { jobId = "job-" + Attached.Count });
            }
            if (path.EndsWith("/existing-sidecar", StringComparison.Ordinal))
            {
                var sent = JsonNode.Parse(body)!;
                if (sent["publishAt"] is not null && DateAnswer?.Invoke(parts[5]) is { } refused) return No(refused, "refused");
                if (!RefuseSides && sent["publishAt"]?.GetValue<string>() is { } date)
                    return Ok(new { outcome = _dated.TryAdd(parts[5], date) ? "added" : _dated[parts[5]] == date ? "unchanged" : "kept" });
                return RefuseSides || RefuseCaptions && sent["captions"] is not null ? No(HttpStatusCode.UnprocessableEntity, "caption_refused") : Ok(new { outcome = "added" });
            }
            if (path.StartsWith("/api/content/videos/", StringComparison.Ordinal))
                return Ok(new { status = _uploads.Values.Any(u => u.Video == parts[^1] && u.Data.Length == u.Length) ? "processing" : "uploading", isDeleted = false });
            if (path == "/api/videos/tus")
            {
                var metadata = request.Headers.GetValues("Upload-Metadata").First().Split(',').Select(p => p.Trim().Split(' ')).ToDictionary(p => p[0], p => System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(p[1])));
                var id = "up" + ++_next;
                _uploads[id] = (metadata["videoId"], long.Parse(request.Headers.GetValues("Upload-Length").First()), new MemoryStream());
                var created = new HttpResponseMessage(HttpStatusCode.Created);
                created.Headers.Location = new Uri("/api/videos/tus/" + id, UriKind.Relative);
                return created;
            }
            if (path.StartsWith("/api/videos/tus/", StringComparison.Ordinal) && _uploads.TryGetValue(parts[^1], out var up))
            {
                if (method == "PATCH")
                {
                    if (up.Data.Length == up.Length) return FakeHandler.Json(HttpStatusCode.Conflict, """{"error":"Upload already completed"}""");
                    if (long.Parse(request.Headers.GetValues("Upload-Offset").First()) != up.Data.Length) return new HttpResponseMessage(HttpStatusCode.Conflict);
                    up.Data.Write(body);
                }
                var answer = new HttpResponseMessage(method == "HEAD" ? HttpStatusCode.OK : HttpStatusCode.NoContent);
                answer.Headers.Add("Upload-Offset", up.Data.Length.ToString());
                return answer;
            }
            return No(HttpStatusCode.NotFound, "not_found");
        }
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Pass(TimeSpan time) => _now += time;
    }

    /// <summary>One computer: its folder, its queue and its pairs.</summary>
    private sealed class Rig : IDisposable
    {
        private readonly string _home = Temp.Folder();
        public readonly string Root = Temp.Folder();
        public readonly Site Site;
        public readonly Clock Clock = new();
        public ImportQueue Queue = null!;
        public FolderPairs Folders = null!;
        public readonly ConcurrentQueue<string> Hashed = new();
        public readonly ConcurrentQueue<Exception> Unexpected = new();
        /// <summary>Uploads wait here</summary>
        public TaskCompletionSource? Gate;
        private int _atGate;
        public Func<QueueItem, Exception?>? FailUpload;
        /// <summary>Send what goes with an upload for real</summary>
        public bool Attaches;
        /// <summary>Files are read through these</summary>
        public ISourceFileSystem Disk = new SourceFileSystem();
        /// <summary>The folder is watched for real</summary>
        public bool Watches;

        public Rig(Site? site = null)
        {
            Site = site ?? new Site();
            Open();
        }

        private sealed class Gated(IImportStep step, Rig rig) : IImportStep
        {
            public ImportStepKind Kind => step.Kind;
            public async Task<StepResult> RunAsync(QueueItem item, IStepContext context, CancellationToken ct)
            {
                if (rig.Gate is { } gate)
                {
                    Interlocked.Increment(ref rig._atGate);
                    try { await gate.Task.WaitAsync(ct); }
                    finally { Interlocked.Decrement(ref rig._atGate); }
                }
                if (rig.FailUpload?.Invoke(item) is { } error) throw error;
                return await step.RunAsync(item, context, ct);
            }
        }

        public void Open(Action? beforeAdding = null)
        {
            var api = new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("tok"), Site);
            var source = new SourceAccess(new UnixNetworkPaths(), Disk, Clock, (_, _) => Task.CompletedTask);
            var steps = new IImportStep[]
            {
                new HashStep(source),
                new ScriptedStep(ImportStepKind.Encode),
                new Gated(new UploadStep(api, new TusClient(Site), new Uri("https://videos.api.example"), _ => Task.FromResult<string?>("tok"), source: source), this),
                Attaches ? new AttachStep(api, source) : new ScriptedStep(ImportStepKind.Attach), new ScriptedStep(ImportStepKind.Transcribe), new ScriptedStep(ImportStepKind.Check), new ScriptedStep(ImportStepKind.Translate),
                new ExistingSidecarStep(api, ImportStepKind.ExistingThumbnail, source), new ExistingSidecarStep(api, ImportStepKind.ExistingDate), new ExistingSidecarStep(api, ImportStepKind.ExistingCaption, source),
            };
            Queue = new ImportQueue(Path.Combine(_home, "queue.json"), steps, time: Clock, backoff: _ => TimeSpan.FromSeconds(10));
            Folders = new FolderPairs(Path.Combine(_home, "folders.db"), Queue, api, source, Clock)
            {
                Ticks = false, WatchFolders = Watches, Failed = Unexpected.Enqueue, AskAgainEvery = TimeSpan.FromMilliseconds(5),
            };
            Folders.Hashing = Hashed.Enqueue;
            Folders.BeforeAdding = beforeAdding;
            Folders.Start();
        }

        public void Close()
        {
            Folders.Dispose();
            Queue.Dispose();
        }

        /// <summary>What the app writes down since it compares every file, as if an earlier version had written the rest.</summary>
        public void ForgetChecked() => Rewrite("files", "'$.checked'");

        /// <summary>As if the version before the questions had written it all.</summary>
        public void ForgetAsks()
        {
            Rewrite("files", "'$.ask', '$.answer', '$.suggestion'");
            Rewrite("pairs", "'$.askTitles'");
        }

        /// <summary>As the version before left a first check that it had not finished: what was read is saved with each file, and no result.</summary>
        public void HalfDoneBefore()
        {
            Rewrite("files", "'$.checked', '$.inDoubt', '$.matched', '$.matchedSize', '$.found'");
            Rewrite("pairs", "'$.result', '$.firstCheckOpen', '$.readWhole', '$.fullCheckWanted'", "'$.firstCheckDone', json('false')");
        }

        private void Rewrite(string table, string without, string? with = null)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(_home, "folders.db"), Pooling = false }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            var json = $"json_remove(CAST(json AS TEXT), {without})";
            command.CommandText = $"UPDATE {table} SET json = CAST({(with is null ? json : $"json_set({json}, {with})")} AS BLOB)";
            Assert.True(command.ExecuteNonQuery() > 0);
        }

        public FolderPair Pair(string? folder = null, string channel = Channel, bool subfolders = true, FolderChoices? choices = null, bool askTitles = true) =>
            Folders.Add(new ImportChannel(channel, "Friday lessons", "friday", null), folder ?? Root, subfolders, choices ?? new(), askTitles);

        public FolderPairView View => Folders.Pairs().Single();
        public FolderFile File(string path) => Folders.Files(View.Pair.Id, f => f.Path == path).Single();
        public string At(string name) => Path.Combine(Root, name);
        public string Bytes(string name, int length, int seed)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(At(name))!);
            return Temp.Bytes(Root, name, length, seed);
        }

        /// <summary>Everything that is due now, in the pairs and the queue.</summary>
        public async Task RunAsync()
        {
            for (var round = 0; round < 4; round++)
            {
                await Folders.TickAsync();
                await DrainAsync();
            }
            Assert.Empty(Unexpected);
        }

        public async Task DrainAsync()
        {
            if (Gate is not null)
            {
                // Until nothing works but the uploads that wait at the gate
                while (Queue.Pump() > 0 || Queue.Items.Count(i => i.Phase == ItemPhase.Running) > Volatile.Read(ref _atGate)) await Task.Delay(2);
                return;
            }
            while (Queue.Pump() > 0 || Queue.HasRunningSteps) await Task.Delay(2);
        }

        public async Task PassAsync(TimeSpan time)
        {
            Clock.Pass(time);
            await RunAsync();
        }

        /// <summary>The first check, and the minute files must stand still.</summary>
        public async Task SettleAsync()
        {
            await RunAsync();
            await PassAsync(TimeSpan.FromSeconds(61));
        }

        public Task RegularAsync() => PassAsync(TimeSpan.FromMinutes(16));

        public void Dispose()
        {
            Gate?.TrySetResult();
            Close();
            foreach (var folder in new[] { Root, _home })
            {
                try { Directory.Delete(folder, true); }
                catch (IOException) { }
            }
        }
    }

    /// <summary>The real disk, which tells how much was read of each file and can stand still in the middle of one.</summary>
    private sealed class CountingDisk : ISourceFileSystem
    {
        private readonly SourceFileSystem _disk = new();
        public readonly ConcurrentDictionary<string, long> Read = new();
        /// <summary>From here on, a read of this file waits until it is given up</summary>
        public (string Name, long At)? Stop;
        public TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SourceStat Stat(string path) => _disk.Stat(path);
        public bool RootAnswers(string path) => _disk.RootAnswers(path);
        public bool FolderExists(string path) => _disk.FolderExists(path);
        public OpenedSource Open(string path)
        {
            var opened = _disk.Open(path);
            return opened with { Stream = new Counted(this, Path.GetFileName(path), opened.Stream) };
        }

        private sealed class Counted(CountingDisk disk, string name, Stream inner) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                if (disk.Stop is { } stop && stop.Name == name && inner.Position >= stop.At)
                {
                    disk.Stopped.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                }
                var count = await inner.ReadAsync(buffer, ct);
                disk.Read.AddOrUpdate(name, count, (_, before) => before + count);
                return count;
            }
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
            public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => inner.Length;
            public override long Position { get => inner.Position; set => inner.Position = value; }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            protected override void Dispose(bool disposing)
            {
                if (disposing) inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }

    private static string[] Snapshot(string folder) => Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
        .Select(p => File.Exists(p) ? $"{p}|{new FileInfo(p).Length}|{File.GetLastWriteTimeUtc(p):O}|{Temp.Sha(p)}" : p).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task The_first_check_shows_what_it_found_and_then_uploads_what_is_new()
    {
        using var rig = new Rig();
        rig.Bytes("new-1.mp4", 5_000, 1);
        rig.Bytes("deep/er/new-2.mov", 6_000, 2);
        var there = rig.Bytes("renamed here.mp4", 7_000, 3);
        rig.Site.Has(Channel, there).Name = "another name.mp4";
        var deleted = rig.Bytes("deleted.mp4", 8_000, 4);
        rig.Site.Has(Channel, deleted, "deleted");
        rig.Bytes("old.wmv", 900, 5);
        Temp.Write(rig.Root, "empty.mp4", "");
        rig.Bytes("half.mp4.part", 800, 6);
        Temp.Write(rig.Root, "notes.txt", "Nothing to do with a video");
        var before = Snapshot(rig.Root);
        rig.Pair();

        await rig.RunAsync();
        var found = rig.View.Pair.Result!;
        Assert.True(found.First);
        Assert.Equal(new FolderCount(2, 11_000), found.New);
        Assert.Equal(new FolderCount(1, 7_000), found.There);
        Assert.Equal(new FolderCount(1, 8_000), found.Deleted);
        Assert.Equal(new FolderCount(3, 1_700), found.Unusable);
        Assert.Equal(["empty", "unfinished", "type"], rig.Folders.Files(rig.View.Pair.Id, f => f.State == FolderFileState.Unusable).Select(f => f.Reason!));
        // Shown first; files must stand still before they go up
        Assert.Empty(rig.Site.Made);

        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal(["new-1.mp4", "new-2.mov"], rig.Site.Made.Order());
        Assert.Equal((3, 0, 0, 1), (rig.View.Uploaded, rig.View.Waiting, rig.View.Failed, rig.View.ToDecide));
        // Only what has the size of something on the channel was read by the check
        Assert.Equal(["deleted.mp4", "renamed here.mp4"], rig.Hashed.Order());
        Assert.Equal(before, Snapshot(rig.Root));
    }

    [Fact]
    public async Task After_the_first_check_only_new_files_go_up_and_the_channel_is_asked_only_for_them()
    {
        using var rig = new Rig();
        rig.Bytes("one.mp4", 5_000, 1);
        rig.Pair();
        await rig.SettleAsync();
        await rig.RegularAsync();
        rig.Site.Calls.Clear();
        await rig.RegularAsync();
        Assert.Empty(rig.Site.Calls);

        rig.Bytes("two.mp4", 5_100, 2);
        await rig.RunAsync();
        Assert.Equal(["one.mp4"], rig.Site.Made);
        await rig.RegularAsync();
        Assert.Equal(["one.mp4"], rig.Site.Made);
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal(["one.mp4", "two.mp4"], rig.Site.Made);
        Assert.Equal(1, rig.Site.Lists);
        Assert.Empty(rig.Hashed);
        await rig.RegularAsync();
        Assert.Equal(2, rig.Site.Made.Count);
    }

    [Fact]
    public async Task Check_now_does_not_wait_for_the_regular_check()
    {
        using var rig = new Rig();
        rig.Pair();
        await rig.SettleAsync();
        rig.Bytes("one.mp4", 5_000, 1);
        await rig.RunAsync();
        Assert.Equal(0, rig.View.Waiting);
        rig.Folders.CheckNow(rig.View.Pair.Id);
        await rig.RunAsync();
        Assert.Equal(1, rig.View.Waiting);
    }

    [Fact]
    public async Task A_file_that_is_still_being_copied_waits_until_it_stands_still()
    {
        using var rig = new Rig();
        rig.Pair();
        await rig.SettleAsync();
        for (var part = 1; part <= 4; part++)
        {
            rig.Bytes("copy.mp4", part * 1_000, 1);
            File.SetLastWriteTimeUtc(rig.At("copy.mp4"), rig.Clock.GetUtcNow().UtcDateTime);
            rig.Folders.CheckNow();
            await rig.PassAsync(TimeSpan.FromSeconds(61));
            Assert.Empty(rig.Site.Made);
        }
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal(["copy.mp4"], rig.Site.Made);
        Assert.Equal(4_000, rig.Site.Items.Single().Size);
    }

    [Fact]
    public async Task A_download_waits_for_its_real_name_and_an_open_file_until_it_is_let_go()
    {
        using var rig = new Rig();
        rig.Bytes("lesson.mp4.crdownload", 3_000, 1);
        var open = rig.Bytes("open.mp4", 4_000, 2);
        rig.Pair();
        using (new FileStream(open, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await rig.SettleAsync();
            Assert.Empty(rig.Site.Made);
        }
        File.Move(rig.At("lesson.mp4.crdownload"), rig.At("lesson.mp4"));
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal(["lesson.mp4", "open.mp4"], rig.Site.Made.Order());
    }

    [Fact]
    public async Task A_side_file_that_comes_later_is_waited_for()
    {
        using var rig = new Rig();
        rig.Bytes("lesson.mp4", 3_000, 1);
        rig.Pair();
        await rig.RunAsync();
        Temp.Write(rig.Root, "lesson.ar.srt", "1\n00:00:01,000 --> 00:00:02,000\nالحمد لله\n");
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Empty(rig.Site.Made);
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal(["lesson.mp4"], rig.Site.Made);
        Assert.Equal("ar", rig.Queue.Items.Single().Video.Captions.Single().Language);
    }

    [Fact]
    public async Task A_folders_videos_carry_their_original_date()
    {
        const string date = "2019-03-04T00:00:00.000Z";
        const string caption = "1\n00:00:01,000 --> 00:00:02,000\nPeace\n";
        using var rig = new Rig();
        rig.Site.Has(Channel, rig.Bytes("there.mp4", 3_000, 1));
        Temp.Write(rig.Root, "there.en.srt", caption);
        rig.Bytes("new.mp4", 4_000, 2);
        foreach (var name in new[] { "there", "new" }) Temp.Write(rig.Root, name + ".info.json", """{"id":"abc","title":"Lesson","upload_date":"20190304"}""");
        rig.Pair();
        await rig.SettleAsync();

        // The first check's new video, and one that comes later
        rig.Bytes("later.mp4", 5_000, 3);
        Temp.Write(rig.Root, "later.info.json", """{"id":"def","title":"Later","upload_date":"20190304"}""");
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal(["new.mp4", "later.mp4"], rig.Site.Made);
        Assert.Equal(3, rig.Queue.Items.Count);
        Assert.All(rig.Queue.Items, i => Assert.Equal((date, true, ItemPhase.Done), (i.Video.Metadata.PublishAt, i.Video.Metadata.HasOriginalDate, i.Phase)));
        // The video that was there gets it with its captions, once
        Assert.Equal([(rig.File("there.mp4").ItemId!, date)], rig.Site.Dates);
        rig.Folders.FullRecheck();
        await rig.RunAsync();
        Assert.Single(rig.Site.Dates);
    }

    private const string March = "2019-03-04T00:00:00.000Z";

    /// <summary>A video the channel has, with only an info file next to it.</summary>
    private static string OnlyInfo(Rig rig, string name, int seed, string day = "20190304")
    {
        var item = rig.Site.Has(Channel, rig.Bytes(name + ".mp4", 3_000 + seed, seed));
        Temp.Write(rig.Root, name + ".info.json", $$"""{"id":"abc","title":"Lesson","upload_date":"{{day}}"}""");
        return item.Id;
    }

    [Fact]
    public async Task A_video_with_only_an_info_file_gets_its_original_date_once()
    {
        using var rig = new Rig();
        var id = OnlyInfo(rig, "lesson", 1);
        rig.Site.Has(Channel, rig.Bytes("plain.mp4", 5_000, 2));
        rig.Site.Has(Channel, rig.Bytes("text.mp4", 6_000, 3));
        Temp.Write(rig.Root, "text.info.json", """{"title":"No date"}""");
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal([(id, March)], rig.Site.Dates);
        Assert.Equal((1, 0), (rig.View.Pair.Result!.Dates, rig.View.Pair.Result.DatesFailed));
        // Nothing of it is in the queue or in the page's counts
        Assert.Empty(rig.Queue.Items);
        Assert.Equal((3, 0, 0, 0), (rig.View.Uploaded, rig.View.Waiting, rig.View.Failed, rig.View.ToDecide));

        for (var i = 0; i < 3; i++) await rig.RegularAsync();
        for (var i = 0; i < 2; i++)
        {
            rig.Folders.FullRecheck();
            await rig.RunAsync();
        }
        rig.Close();
        rig.Open();
        await rig.RegularAsync();
        rig.Folders.FullRecheck();
        await rig.RunAsync();
        Assert.Single(rig.Site.Dates);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_date_that_goes_with_captions_is_sent_once_across_a_crash(bool before)
    {
        using var rig = new Rig();
        var id = OnlyInfo(rig, "lesson", 1);
        Temp.Write(rig.Root, "lesson.en.srt", "1\n00:00:01,000 --> 00:00:02,000\nPeace\n");
        rig.Close();
        rig.Open(beforeAdding: before ? () => throw new InvalidOperationException("The app ends here") : null);
        if (!before) rig.Folders.AfterAdding = () => throw new InvalidOperationException("The app ends here");
        rig.Pair();
        await rig.Folders.TickAsync();
        rig.Unexpected.Clear();
        rig.Close();
        rig.Open();
        for (var i = 0; i < 2; i++) await rig.SettleAsync();
        rig.Folders.FullRecheck();
        await rig.RunAsync();
        Assert.Equal([(id, March)], rig.Site.Dates);
        Assert.Equal(2, rig.Site.Sides);
    }

    [Fact]
    public async Task A_date_that_was_sent_is_not_sent_again_when_its_captions_failed_and_the_folder_moved()
    {
        using var rig = new Rig();
        var id = OnlyInfo(rig, "captions", 1);
        var alone = OnlyInfo(rig, "alone", 2);
        Temp.Write(rig.Root, "captions.en.srt", "1\n00:00:01,000 --> 00:00:02,000\nPeace\n");
        rig.Site.RefuseCaptions = true;
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal(1, rig.View.Failed);
        Assert.Equal([alone, id], rig.Site.Dates.Select(d => d.Item).OrderBy(i => i == id));

        rig.Site.RefuseCaptions = false;
        var moved = rig.Root + " moved";
        Directory.Move(rig.Root, moved);
        try
        {
            var pair = rig.View.Pair;
            await rig.Folders.EditAsync(pair.Id, pair.Channel!, moved, pair.Subfolders, pair.Choices);
            await rig.SettleAsync();
            Assert.Equal(0, rig.View.Failed);
            Assert.Equal(2, rig.Site.Dates.Count);
        }
        finally { Directory.Move(moved, rig.Root); }
    }

    [Fact]
    public async Task Another_date_in_the_info_file_is_sent_by_a_full_recheck_alone()
    {
        using var rig = new Rig();
        var id = OnlyInfo(rig, "lesson", 1);
        rig.Pair();
        await rig.SettleAsync();
        // Other words and the same date: nothing to send
        Temp.Write(rig.Root, "lesson.info.json", """{"id":"abc","title":"Another title","upload_date":"20190304"}""");
        rig.Folders.FullRecheck();
        await rig.RunAsync();
        Assert.Single(rig.Site.Dates);

        Temp.Write(rig.Root, "lesson.info.json", """{"id":"abc","title":"The right day","upload_date":"20190305"}""");
        await rig.RegularAsync();
        Assert.Single(rig.Site.Dates);
        rig.Folders.FullRecheck();
        await rig.RunAsync();
        await rig.RegularAsync();
        Assert.Equal([(id, March), (id, "2019-03-05T00:00:00.000Z")], rig.Site.Dates);
        // The site keeps the first one, and the page says so
        Assert.Equal((0, 1, 0), (rig.View.Pair.Result!.Dates, rig.View.Pair.Result.DatesKept, rig.View.Pair.Result.DatesFailed));
    }

    [Fact]
    public async Task A_refused_date_waits_for_the_next_full_recheck()
    {
        using var rig = new Rig();
        var bad = OnlyInfo(rig, "bad", 1);
        OnlyInfo(rig, "good", 2);
        rig.Site.DateAnswer = id => id == bad ? HttpStatusCode.UnprocessableEntity : null;
        rig.Pair();
        await rig.SettleAsync();
        for (var i = 0; i < 3; i++) await rig.RegularAsync();
        Assert.Equal(2, rig.Site.Dates.Count);
        Assert.Equal((1, 1, FolderProblem.None), (rig.View.Pair.Result!.Dates, rig.View.Pair.Result.DatesFailed, rig.View.Problem));

        rig.Site.DateAnswer = null;
        rig.Folders.FullRecheck();
        await rig.RunAsync();
        Assert.Equal([bad, bad], rig.Site.Dates.Select(d => d.Item).Where(i => i == bad));
        Assert.Equal((3, 1, 0), (rig.Site.Dates.Count, rig.View.Pair.Result!.Dates, rig.View.Pair.Result.DatesFailed));
    }

    [Fact]
    public async Task A_site_that_fails_on_dates_is_asked_again_a_few_times_and_across_a_restart()
    {
        using var rig = new Rig();
        var broken = OnlyInfo(rig, "broken", 1);
        var fine = OnlyInfo(rig, "fine", 2);
        rig.Site.DateAnswer = _ => HttpStatusCode.BadGateway;
        rig.Pair();
        await rig.RunAsync();
        Assert.Equal(FolderProblem.SiteUnreachable, rig.View.Problem);
        rig.Close();
        rig.Open();
        rig.Site.DateAnswer = id => id == broken ? HttpStatusCode.InternalServerError : null;
        for (var i = 0; i < 6; i++) await rig.PassAsync(TimeSpan.FromSeconds(61));
        for (var i = 0; i < 3; i++) await rig.RegularAsync();
        Assert.Equal(FolderProblem.None, rig.View.Problem);
        Assert.Equal((1, 1), (rig.View.Pair.Result!.Dates, rig.View.Pair.Result.DatesFailed));
        Assert.InRange(rig.Site.Dates.Count(d => d.Item == broken), 3, 4);
        Assert.InRange(rig.Site.Dates.Count(d => d.Item == fine), 1, 2);
    }

    [Fact]
    public async Task Thousands_of_dates_go_past_the_queue()
    {
        using var rig = new Rig();
        for (var i = 0; i < 2_000; i++) OnlyInfo(rig, $"part {i % 4}/lesson {i}", i + 1);
        rig.Pair();
        await rig.Folders.TickAsync();
        await rig.Folders.TickAsync();
        Assert.Empty(rig.Unexpected);
        Assert.Empty(rig.Queue.Items);
        Assert.Equal(2_000, rig.Site.Dates.Select(d => d.Item).Distinct().Count());
        Assert.Equal((2_000, 2_000), (rig.Site.Dates.Count, rig.View.Pair.Result!.Dates));
    }

    [Fact]
    public async Task A_renamed_or_moved_file_is_not_uploaded_again_and_is_not_read_whole()
    {
        using var rig = new Rig();
        rig.Bytes("lessons/a.mp4", 3_000_000, 1);
        rig.Bytes("lessons/b.mp4", 3_000_000, 2);
        var same = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(rig.At("lessons/a.mp4"), same);
        File.SetLastWriteTimeUtc(rig.At("lessons/b.mp4"), same);
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal(2, rig.Site.Made.Count);
        var a = rig.File("lessons/a.mp4").VideoId;

        // The two have one size and one date: their content says which is which
        Directory.Move(rig.At("lessons"), rig.At("2026"));
        File.Move(rig.At("2026/a.mp4"), rig.At("2026/first lesson.mp4"));
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal(2, rig.Site.Made.Count);
        Assert.Equal(a, rig.File("2026/first lesson.mp4").VideoId);
        Assert.Equal((2, 2), (rig.View.Uploaded, rig.View.Files));
        Assert.Empty(rig.Hashed);
        Assert.Equal(2, rig.Queue.Items.Count);
    }

    [Fact]
    public async Task A_file_renamed_while_it_waits_in_the_queue_keeps_its_place()
    {
        using var rig = new Rig { Gate = new() };
        rig.Bytes("a.mp4", 3_000, 1);
        rig.Pair();
        await rig.SettleAsync();
        var id = rig.Queue.Items.Single().Id;
        File.Move(rig.At("a.mp4"), rig.At("b.mp4"));
        await rig.RegularAsync();
        Assert.Equal((id, rig.At("b.mp4")), (rig.Queue.Items.Single().Id, rig.Queue.Items.Single().Video.Path));
        rig.Gate.SetResult();
        rig.Gate = null;
        await rig.PassAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(["b.mp4"], rig.Site.Made);
        Assert.Equal((1, 0, 0), (rig.View.Uploaded, rig.View.Failed, rig.View.ToDecide));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_crash_around_adding_to_the_queue_neither_loses_a_file_nor_uploads_it_twice(bool before)
    {
        using var rig = new Rig();
        rig.Bytes("a.mp4", 3_000, 1);
        rig.Bytes("b.mp4", 3_100, 2);
        rig.Pair();
        await rig.RunAsync();
        if (before)
        {
            rig.Folders.BeforeAdding = () => throw new OutOfMemoryException("The app ended here");
            rig.Clock.Pass(TimeSpan.FromSeconds(61));
            await rig.Folders.TickAsync();
            Assert.Single(rig.Unexpected);
            rig.Unexpected.Clear();
            Assert.Empty(rig.Queue.Items);
        }
        else
        {
            rig.Gate = new();
            await rig.PassAsync(TimeSpan.FromSeconds(61));
            Assert.Equal(2, rig.Queue.Items.Count);
            rig.Gate = null;
        }
        rig.Close();
        rig.Open();
        await rig.SettleAsync();
        Assert.Equal(["a.mp4", "b.mp4"], rig.Site.Made.Order());
        Assert.Equal((2, 0, 0), (rig.View.Uploaded, rig.View.Waiting, rig.View.ToDecide));
    }

    [Fact]
    public async Task A_folder_that_goes_away_is_the_pairs_state_and_goes_on_by_itself()
    {
        using var rig = new Rig();
        rig.Bytes("done.mp4", 3_000, 1);
        rig.Pair();
        await rig.SettleAsync();
        rig.Gate = new();
        rig.Bytes("a.mp4", 3_100, 2);
        rig.Bytes("b.mp4", 3_200, 3);
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal(2, rig.View.Waiting);

        var elsewhere = rig.Root + "-unplugged";
        Directory.Move(rig.Root, elsewhere);
        rig.Gate.SetResult();
        rig.Gate = null;
        await rig.DrainAsync();
        await rig.RunAsync();
        Assert.Equal(FolderProblem.FolderMissing, rig.View.Problem);
        Assert.Equal((1, 2, 0, 0), (rig.View.Uploaded, rig.View.Waiting, rig.View.Failed, rig.View.ToDecide));
        Assert.All(rig.Queue.Items.Where(i => i.Phase != ItemPhase.Done), i =>
        {
            Assert.Equal((ItemPhase.Held, true), (i.Phase, i.HeldByFolder));
            Assert.All(i.Steps.Where(s => s.Kind == ImportStepKind.Upload), s => Assert.Equal((0, StepStatus.Pending), (s.Attempts, s.Status)));
        });
        for (var i = 0; i < 20; i++) await rig.PassAsync(TimeSpan.FromMinutes(1));
        Assert.Equal((1, 2, 0), (rig.View.Uploaded, rig.View.Waiting, rig.View.Failed));

        Directory.Move(elsewhere, rig.Root);
        await rig.PassAsync(TimeSpan.FromSeconds(31));
        Assert.Equal(FolderProblem.None, rig.View.Problem);
        Assert.Equal(["a.mp4", "b.mp4", "done.mp4"], rig.Site.Made.Order());
        Assert.Equal(3, rig.View.Uploaded);
    }

    [Fact]
    public async Task An_empty_answer_from_a_folder_that_had_files_is_not_believed_at_once()
    {
        using var rig = new Rig { Gate = new() };
        rig.Bytes("a.mp4", 3_000, 1);
        rig.Pair();
        await rig.SettleAsync();
        File.Move(rig.At("a.mp4"), rig.Root + ".mp4");
        await rig.RegularAsync();
        Assert.Equal(FolderProblem.FolderEmpty, rig.View.Problem);
        Assert.Single(rig.Queue.Items);
        // It is empty: a second look says the same
        await rig.PassAsync(TimeSpan.FromSeconds(31));
        Assert.Equal(FolderProblem.None, rig.View.Problem);
        Assert.Empty(rig.Queue.Items);
        File.Delete(rig.Root + ".mp4");
    }

    [Fact]
    public async Task A_full_recheck_finds_what_was_missed_and_uploads_nothing_twice()
    {
        using var rig = new Rig();
        foreach (var (name, seed) in new[] { ("fine", 1), ("vanished", 2), ("broken", 3), ("captions", 4), ("info", 5), ("fails", 6) }) rig.Bytes(name + ".mp4", 3_000 + seed, seed);
        Temp.Write(rig.Root, "info.json", """{"title":"First"}""");
        rig.FailUpload = item => item.Video.FileName == "fails.mp4" ? new StepFailedException("upload_refused", "Refused", false) : null;
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal((5, 1), (rig.View.Uploaded, rig.View.Failed));

        rig.FailUpload = null;
        rig.Site.Items.RemoveAll(i => i.Name == "vanished.mp4");
        rig.Site.Items.Single(i => i.Name == "broken.mp4").Is = "needs_file";
        Temp.Write(rig.Root, "captions.ar.srt", "1\n00:00:01,000 --> 00:00:02,000\nالحمد لله\n");
        Temp.Write(rig.Root, "info.json", """{"title":"Second title"}""");
        rig.Queue.ClearDone();
        // A regular check leaves all of that alone
        await rig.RegularAsync();
        Assert.Equal(5, rig.Site.Made.Count);

        rig.Folders.FullRecheck(rig.View.Pair.Id);
        await rig.RunAsync();
        Assert.Equal(["broken.mp4", "captions.mp4", "fine.mp4", "info.mp4", "vanished.mp4", "broken.mp4", "vanished.mp4", "fails.mp4"], rig.Site.Made.Take(5).Order().Concat(rig.Site.Made.Skip(5).Take(3).OrderBy(n => n == "fails.mp4").ThenBy(n => n)));
        var found = rig.View.Pair.Result!;
        Assert.False(found.First);
        Assert.Equal((3, 3, 1, 1), (found.New.Files, found.There.Files, found.SideFiles.Files, found.InfoFiles.Files));
        Assert.Equal((6, 0, 0), (rig.View.Uploaded, rig.View.Failed, rig.View.Waiting));
        Assert.Single(rig.Site.Calls, c => c.Path.EndsWith("/existing-sidecar") && c.Path.Contains(rig.File("captions.mp4").ItemId!));
        // Its text on the site is the site's
        Assert.True(rig.File("info.mp4").InfoFound);
        // What the files are is remembered: nothing was read again
        Assert.Empty(rig.Hashed);

        rig.Folders.FullRecheck();
        await rig.RunAsync();
        Assert.Equal(8, rig.Site.Made.Count);
        Assert.Single(rig.Site.Calls, c => c.Path.EndsWith("/existing-sidecar"));
        Assert.Equal((0, 6), (rig.View.Pair.Result!.New.Files, rig.View.Pair.Result.There.Files));
    }

    private const string Srt = "1\n00:00:01,000 --> 00:00:02,000\nالحمد لله\n";

    /// <summary>A video the channel had before the pair was made, with captions and a thumbnail next to it.</summary>
    private static Rig WithSides()
    {
        var rig = new Rig();
        rig.Site.Has(Channel, rig.Bytes("there.mp4", 3_000, 1));
        Temp.Write(rig.Root, "there.ar.srt", Srt);
        rig.Bytes("there.jpg", 500, 2);
        rig.Pair();
        return rig;
    }

    /// <summary>Regular checks, the app started again, and more of them.</summary>
    private static async Task GoesOnAsync(Rig rig)
    {
        for (var i = 0; i < 3; i++) await rig.RegularAsync();
        rig.Close();
        rig.Open();
        for (var i = 0; i < 3; i++) await rig.RegularAsync();
    }

    [Fact]
    public async Task Captions_and_thumbnail_of_a_video_that_was_there_are_sent_once()
    {
        using var rig = WithSides();
        await rig.RunAsync();
        Assert.Equal(ItemPhase.Done, rig.Queue.Items.Single().Phase);
        Assert.Equal(2, rig.Site.Sides);
        await GoesOnAsync(rig);
        Assert.Single(rig.Queue.Items);
        Assert.Equal(2, rig.Site.Sides);
        // The page still says what the first check found
        Assert.True(rig.File("there.mp4").SideFound);
        Assert.Equal((1, 1, 0, 0), (rig.View.Pair.Result!.SideFiles.Files, rig.View.Uploaded, rig.View.Waiting, rig.View.Failed));
        rig.Folders.FullRecheck();
        await rig.RunAsync();
        Assert.Equal((false, 0), (rig.File("there.mp4").SideFound, rig.View.Pair.Result!.SideFiles.Files));
        Assert.Single(rig.Queue.Items);
        Assert.Equal(2, rig.Site.Sides);
        Assert.Empty(rig.Site.Made);
    }

    [Fact]
    public async Task Captions_a_person_takes_out_of_the_queue_stay_out()
    {
        using var rig = WithSides();
        await rig.Folders.TickAsync();
        rig.Queue.Remove(rig.Queue.Items.Single().Id);
        await GoesOnAsync(rig);
        Assert.Empty(rig.Queue.Items);
        rig.Folders.FullRecheck();
        await rig.RunAsync();
        Assert.Empty(rig.Queue.Items);
        Assert.Equal(0, rig.Site.Sides);
        Assert.Equal((FolderFileState.OnChannel, 0), (rig.File("there.mp4").State, rig.View.ToDecide));
    }

    [Fact]
    public async Task A_full_recheck_sends_captions_thumbnail_and_date_again_when_all_were_refused()
    {
        using var rig = WithSides();
        Temp.Write(rig.Root, "there.info.json", """{"id":"abc","title":"Lesson","upload_date":"20190304"}""");
        rig.Site.RefuseSides = true;
        await rig.RunAsync();
        var item = rig.Queue.Items.Single();
        Assert.Equal(3, item.Steps.Count(s => s.Status == StepStatus.Failed));
        var sent = rig.Site.Sides;
        rig.Site.RefuseSides = false;
        rig.Folders.FullRecheck();
        await rig.RunAsync();
        Assert.Equal((ItemPhase.Done, sent + 3), (rig.Queue.Items.Single().Phase, rig.Site.Sides));
        rig.Folders.FullRecheck();
        await rig.RunAsync();
        Assert.Equal((1, sent + 3), (rig.Queue.Items.Count, rig.Site.Sides));
        Assert.Empty(rig.Site.Made);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_date_that_was_put_right_since_is_not_sent_as_it_was(bool captionsToo)
    {
        using var rig = WithSides();
        Temp.Write(rig.Root, "there.info.json", """{"id":"abc","title":"Lesson","upload_date":"20190304"}""");
        rig.Site.DateAnswer = _ => HttpStatusCode.UnprocessableEntity;
        rig.Site.RefuseCaptions = captionsToo;
        await rig.RunAsync();
        Assert.Equal(1, rig.View.Failed);
        var before = rig.Site.Dates.Count;

        Temp.Write(rig.Root, "there.info.json", """{"id":"abc","title":"Lesson","upload_date":"20190305"}""");
        (rig.Site.DateAnswer, rig.Site.RefuseCaptions) = (null, false);
        rig.Folders.FullRecheck();
        await rig.RunAsync();
        await rig.RegularAsync();
        rig.Folders.FullRecheck();
        await rig.RunAsync();
        Assert.Equal(["2019-03-05T00:00:00.000Z"], rig.Site.Dates.Skip(before).Select(d => d.Date));
        Assert.Equal((ItemPhase.Done, 0), (rig.Queue.Items.Single().Phase, rig.View.Failed));
    }

    private const string Fifth = "2019-03-05T00:00:00.000Z";

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_date_put_right_after_the_upload_is_the_one_that_is_sent(bool recheck, bool partTaken)
    {
        using var rig = new Rig { Attaches = true };
        rig.Close();
        rig.Open();
        rig.Bytes("new.mp4", 4_000, 1);
        // More captions than one request takes: the first carries the date
        if (partTaken)
            foreach (var language in "ar en fr de es it tr ur fa id ms bn hi ru nl pt sv pl uk sw ha so".Split(' ')) Temp.Write(rig.Root, $"new.{language}.srt", Srt);
        void Info(string day) => Temp.Write(rig.Root, "new.info.json", $$"""{"id":"abc","title":"Lesson","upload_date":"{{day}}"}""");
        Info("20190304");
        rig.Site.AttachesTaken = partTaken ? 1 : 0;
        rig.Pair();
        await rig.SettleAsync();
        var item = rig.Queue.Items.Single();
        Assert.Equal((ItemPhase.Failed, ImportStepKind.Attach), (item.Phase, item.CurrentStep!.Kind));
        Assert.Equal(partTaken ? [March] : Array.Empty<string?>(), rig.Site.Attached);

        Info("20190305");
        rig.Site.AttachesTaken = int.MaxValue;
        if (recheck) rig.Folders.FullRecheck();
        else rig.Queue.Retry(item.Id);
        await rig.RunAsync();
        Assert.Equal(ItemPhase.Done, item.Phase);
        // A part the site has is not sent again, so its date is not either
        Assert.Equal(partTaken ? [March, null] : new string?[] { Fifth }, rig.Site.Attached);
        for (var i = 0; i < 2; i++)
        {
            rig.Folders.FullRecheck();
            await rig.RunAsync();
        }
        Assert.All(rig.Site.Dates, d => Assert.Equal(Fifth, d.Date));
        if (partTaken) Assert.Single(rig.Site.Dates);
        Assert.Single(rig.Site.Made);
    }

    /// <summary>What keeps the info files from being read when the date is about to be sent.</summary>
    private static IDisposable Unreadable(Rig rig, string name, string how)
    {
        var info = rig.At(name);
        if (how == "locked") return new FileStream(info, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (how == "half written")
        {
            File.WriteAllText(info, "{\"publishAt\":\"20");
            return new MemoryStream();
        }
        var away = rig.Root + " away";
        Directory.Move(rig.Root, away);
        return new Back(() => Directory.Move(away, rig.Root));
    }

    private sealed class Back(Action back) : IDisposable
    {
        public void Dispose() => back();
    }

    [Theory]
    [InlineData("gone", false)]
    [InlineData("gone", true)]
    [InlineData("locked", false)]
    [InlineData("half written", false)]
    [InlineData("half written", true)]
    public async Task What_goes_with_an_upload_needs_no_info_file_to_be_sent(string how, bool scheduled)
    {
        using var rig = new Rig { Attaches = true };
        rig.Close();
        rig.Open();
        rig.Bytes("new.mp4", 4_000, 1);
        // A date to come publishes the video then: without it, it would be public at once
        Temp.Write(rig.Root, "new.json", scheduled ? """{"publishAt":"2099-01-01T00:00:00Z"}""" : """{"publishAt":"2019-03-04T00:00:00Z"}""");
        rig.Site.AttachesTaken = 0;
        rig.Pair();
        await rig.SettleAsync();
        var item = rig.Queue.Items.Single();
        var date = item.Video.Metadata.PublishAt;
        Assert.StartsWith(scheduled ? "2099" : "2019", date);
        Assert.Equal((ItemPhase.Failed, ImportStepKind.Attach), (item.Phase, item.CurrentStep!.Kind));

        rig.Site.AttachesTaken = int.MaxValue;
        using (Unreadable(rig, "new.json", how))
        {
            rig.Queue.Retry(item.Id);
            await rig.DrainAsync();
            Assert.Equal((ItemPhase.Done, 1), (item.Phase, item.Steps.Single(s => s.Kind == ImportStepKind.Attach).Attempts));
        }
        Assert.Equal([date], rig.Site.Attached);
    }

    [Theory]
    [InlineData("gone")]
    [InlineData("locked")]
    [InlineData("half written")]
    public async Task A_date_alone_needs_no_info_file_to_be_sent(string how)
    {
        using var rig = WithSides();
        Temp.Write(rig.Root, "there.info.json", """{"id":"abc","title":"Lesson","upload_date":"20190304"}""");
        rig.Site.DateAnswer = _ => HttpStatusCode.UnprocessableEntity;
        await rig.RunAsync();
        var (item, before) = (rig.Queue.Items.Single(), rig.Site.Dates.Count);
        Assert.Equal(ImportStepKind.ExistingDate, item.CurrentStep!.Kind);
        rig.Site.DateAnswer = null;
        using (Unreadable(rig, "there.info.json", how))
        {
            rig.Queue.Retry(item.Id);
            await rig.DrainAsync();
            Assert.Equal(ItemPhase.Done, item.Phase);
        }
        Assert.Equal([March], rig.Site.Dates.Skip(before).Select(d => d.Date));
    }

    private const string ToCome = "2099-01-01T00:00:00Z";
    private const string Table = "filename,title,publish_at\nnew.mp4,Lesson,2099-01-01T00:00:00Z\n";

    /// <summary>A video that is meant for a date to come, in a pair whose first check is over, found by the watcher or by a regular check.</summary>
    private static async Task<(Rig Rig, Func<Task> Look)> Later(bool watched)
    {
        var rig = new Rig { Attaches = true, Watches = watched };
        rig.Close();
        rig.Open();
        rig.Pair();
        await rig.SettleAsync();
        return (rig, watched ? Told : rig.RegularAsync);

        async Task Told()
        {
            // The regular check is a quarter of an hour away: one within seconds is the watcher's
            for (var i = 0; rig.View.NextCheckAt is not { } next || next > rig.Clock.GetUtcNow().AddSeconds(11); i++)
            {
                Assert.True(i < 1_000, "The watcher said nothing");
                await Task.Delay(20);
            }
            await rig.PassAsync(TimeSpan.FromSeconds(11));
        }
    }

    [Theory]
    [InlineData("new.json", "half written", false)]
    [InlineData("new.json", "half written", true)]
    [InlineData("new.json", "locked", false)]
    [InlineData("new.json", "locked", true)]
    [InlineData("new.info.json", "half written", false)]
    [InlineData("new.info.json", "half written", true)]
    [InlineData("metadata.csv", "locked", false)]
    [InlineData("metadata.csv", "locked", true)]
    public async Task A_new_video_whose_info_file_cannot_be_read_waits_until_it_can(string name, string how, bool watched)
    {
        var (rig, look) = await Later(watched);
        using var _ = rig;
        var whole = name switch
        {
            "metadata.csv" => Table,
            "new.json" => $$"""{"publishAt":"{{ToCome}}"}""",
            _ => """{"id":"abc","title":"Lesson","upload_date":"20190304"}""",
        };
        Temp.Write(rig.Root, name, whole);
        using (Unreadable(rig, name, how))
        {
            rig.Bytes("new.mp4", 4_000, 1);
            await look();
            await rig.PassAsync(TimeSpan.FromSeconds(61));
            // Not once a minute: at every check
            for (var i = 0; i < 3; i++) await rig.RegularAsync();
            Assert.Empty(rig.Queue.Items);
            Assert.Empty(rig.Site.Made);
            Assert.Equal((FolderFileState.New, name == "metadata.csv" ? "table_unreadable" : "info_unreadable"), (rig.File("new.mp4").State, rig.File("new.mp4").Reason));
            Assert.Equal((1, 1, FolderProblem.None), (rig.View.Waiting, rig.View.Held, rig.View.Problem));
            Assert.True(rig.View.NextCheckAt > rig.Clock.GetUtcNow().AddMinutes(10));
        }
        if (how == "half written")
        {
            Temp.Write(rig.Root, name, whole);
            await look();
            await rig.PassAsync(TimeSpan.FromSeconds(61));
        }
        else await rig.RegularAsync();
        Assert.Equal(["new.mp4"], rig.Site.Made);
        Assert.StartsWith(name == "new.info.json" ? "2019-03-04" : "2099-01-01", Assert.Single(rig.Site.Attached));
        Assert.Equal((1, 0, 0), (rig.View.Uploaded, rig.View.Waiting, rig.View.Held));
        Assert.Null(rig.File("new.mp4").Reason);
    }

    [Fact]
    public async Task The_first_check_holds_a_video_back_too_and_a_restart_or_full_recheck_does_not_let_it_go()
    {
        using var rig = new Rig { Attaches = true };
        rig.Close();
        rig.Open();
        rig.Bytes("new.mp4", 4_000, 1);
        rig.Bytes("fine.mp4", 5_000, 2);
        Temp.Write(rig.Root, "new.json", "{\"publishAt\":\"20");
        rig.Pair();
        await rig.SettleAsync();
        rig.Close();
        rig.Open();
        rig.Folders.FullRecheck();
        await rig.RunAsync();
        Assert.Equal(["fine.mp4"], rig.Site.Made);
        Assert.Equal((1, "info_unreadable"), (rig.View.Held, rig.File("new.mp4").Reason));

        // Taking the file away is an answer as well
        File.Delete(rig.At("new.json"));
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal(["fine.mp4", "new.mp4"], rig.Site.Made);
        Assert.Equal(0, rig.View.Held);
    }

    [Fact]
    public async Task A_date_that_cannot_be_understood_holds_the_video_back_until_it_is_corrected()
    {
        using var rig = new Rig { Attaches = true };
        rig.Close();
        rig.Open();
        rig.Bytes("new.mp4", 4_000, 1);
        Temp.Write(rig.Root, "new.json", """{"publishAt":"31/02/2099"}""");
        rig.Pair();
        await rig.SettleAsync();
        await rig.RegularAsync();
        Assert.Empty(rig.Site.Made);
        Assert.Equal("value_unclear", rig.File("new.mp4").Reason);
        Temp.Write(rig.Root, "new.json", $$"""{"publishAt":"{{ToCome}}"}""");
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.StartsWith("2099-01-01", Assert.Single(rig.Site.Attached));
    }

    [Theory]
    [InlineData("new.json")]
    [InlineData("metadata.csv")]
    public async Task A_video_waits_while_its_info_file_is_still_being_written(string name)
    {
        using var rig = new Rig { Attaches = true };
        rig.Close();
        rig.Open();
        rig.Bytes("new.mp4", 4_000, 1);
        // It can be read, and what matters is not in it yet
        Temp.Write(rig.Root, name, name == "new.json" ? "{}" : "filename,title,publish_at\n");
        rig.Pair();
        await rig.RunAsync();
        Temp.Write(rig.Root, name, name == "new.json" ? $$"""{"publishAt":"{{ToCome}}"}""" : Table);
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Empty(rig.Queue.Items);
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.StartsWith("2099-01-01", Assert.Single(rig.Site.Attached));
    }

    [Fact]
    public async Task A_queued_video_that_is_moved_keeps_its_date_when_the_info_file_cannot_be_read_there()
    {
        using var rig = new Rig { Attaches = true, Gate = new() };
        rig.Close();
        rig.Open();
        rig.Bytes("new.mp4", 4_000, 1);
        Temp.Write(rig.Root, "new.json", $$"""{"publishAt":"{{ToCome}}"}""");
        rig.Pair();
        await rig.SettleAsync();
        File.Move(rig.At("new.mp4"), rig.At("moved.mp4"));
        File.Delete(rig.At("new.json"));
        Temp.Write(rig.Root, "moved.json", "{\"publishAt\":\"20");
        await rig.RegularAsync();
        Assert.Equal(rig.At("moved.mp4"), rig.Queue.Items.Single().Video.Path);
        rig.Gate.SetResult();
        rig.Gate = null;
        await rig.PassAsync(TimeSpan.FromMinutes(1));
        Assert.StartsWith("2099-01-01", Assert.Single(rig.Site.Attached));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_date_of_a_video_on_the_channel_that_cannot_be_read_is_sent_by_a_later_full_recheck(bool captions)
    {
        using var rig = new Rig();
        var id = OnlyInfo(rig, "lesson", 1);
        if (captions) Temp.Write(rig.Root, "lesson.ar.srt", Srt);
        rig.Pair();
        // Closed to others: the file itself does not change afterwards
        using (Unreadable(rig, "lesson.info.json", "locked")) await rig.SettleAsync();
        Assert.Empty(rig.Site.Dates);
        Assert.Equal(1, rig.View.Pair.Result!.DatesFailed);
        rig.Folders.FullRecheck();
        await rig.RunAsync();
        Assert.Equal([(id, March)], rig.Site.Dates);
    }

    [Fact]
    public async Task Reading_the_date_again_stops_when_the_video_is_paused()
    {
        using var rig = new Rig { Attaches = true };
        rig.Close();
        rig.Open();
        rig.Bytes("new.mp4", 4_000, 1);
        Temp.Write(rig.Root, "new.json", """{"publishAt":"2019-03-04T00:00:00Z"}""");
        rig.Site.AttachesTaken = 0;
        rig.Pair();
        await rig.SettleAsync();
        var item = rig.Queue.Items.Single();
        rig.Site.AttachesTaken = int.MaxValue;
        var read = rig.Queue.DateNow!;
        Assert.ThrowsAny<OperationCanceledException>(() => read(item, new CancellationToken(true)));

        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Queue.DateNow = (it, ct) =>
        {
            reading.TrySetResult();
            ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(20));
            return read(it, ct);
        };
        rig.Queue.Retry(item.Id);
        rig.Queue.Pump();
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(20));
        rig.Queue.Pause(item.Id);
        await Temp.WaitUntil(() => !rig.Queue.HasRunningSteps, 20_000);
        Assert.Equal((ItemPhase.Paused, 0), (item.Phase, item.Steps.Single(s => s.Kind == ImportStepKind.Attach).Attempts));
        Assert.Empty(rig.Site.Attached);
        rig.Queue.DateNow = read;
        rig.Queue.Resume(item.Id);
        await rig.DrainAsync();
        Assert.Equal((ItemPhase.Done, 1), (item.Phase, rig.Site.Attached.Count));
    }

    [Theory]
    [InlineData("new.json", """{"title":"Lesson","publishAt":"2099-01-01T00:00:00Z"}""")]
    [InlineData("metadata.csv", "file,title,publish_at\nnew.mp4,Lesson,2099-01-01T00:00:00Z\n")]
    public async Task A_schedule_and_a_persons_tags_stay_when_the_date_is_read_again(string name, string text)
    {
        using var rig = new Rig { Attaches = true };
        rig.Close();
        rig.Open();
        rig.Bytes("new.mp4", 4_000, 1);
        Temp.Write(rig.Root, name, text);
        rig.Site.AttachesTaken = 0;
        rig.Pair();
        await rig.SettleAsync();
        var item = rig.Queue.Items.Single();
        rig.Queue.SetTags(item.Id, ["chosen"]);
        var before = item.Video.Metadata;
        rig.Site.AttachesTaken = int.MaxValue;
        rig.Queue.Retry(item.Id);
        await rig.RunAsync();
        Assert.StartsWith("2099-01-01", before.PublishAt);
        Assert.Equal([before.PublishAt], rig.Site.Attached);
        Assert.Equal((ItemPhase.Done, "chosen"), (item.Phase, Assert.Single(item.Video.Metadata.Tags)));
    }

    [Fact]
    public async Task A_retry_alone_sends_a_refused_date_as_it_is_now()
    {
        using var rig = WithSides();
        Temp.Write(rig.Root, "there.info.json", """{"id":"abc","title":"Lesson","upload_date":"20190304"}""");
        rig.Site.RefuseSides = true;
        await rig.RunAsync();
        var before = rig.Site.Dates.Count;
        Temp.Write(rig.Root, "there.info.json", """{"id":"abc","title":"Lesson","upload_date":"20190305"}""");
        rig.Site.RefuseSides = false;
        rig.Queue.Retry(rig.Queue.Items.Single().Id);
        await rig.RunAsync();
        rig.Folders.FullRecheck();
        await rig.RunAsync();
        Assert.Equal([Fifth], rig.Site.Dates.Skip(before).Select(d => d.Date));
        Assert.Equal(ItemPhase.Done, rig.Queue.Items.Single().Phase);
    }

    [Fact]
    public async Task Captions_the_site_refuses_fail_once_and_a_full_recheck_tries_them_again()
    {
        using var rig = WithSides();
        rig.Site.RefuseCaptions = true;
        await rig.RunAsync();
        var (id, sent) = (rig.Queue.Items.Single().Id, rig.Site.Sides);
        Assert.Equal((ItemPhase.Failed, 1), (rig.Queue.Items.Single().Phase, rig.View.Failed));
        await GoesOnAsync(rig);
        Assert.Equal((id, sent), (rig.Queue.Items.Single().Id, rig.Site.Sides));
        rig.Site.RefuseCaptions = false;
        rig.Folders.FullRecheck();
        await rig.RunAsync();
        Assert.Equal((id, ItemPhase.Done, sent + 1), (rig.Queue.Items.Single().Id, rig.Queue.Items.Single().Phase, rig.Site.Sides));
        await GoesOnAsync(rig);
        Assert.Equal((1, sent + 1), (rig.Queue.Items.Count, rig.Site.Sides));
    }

    [Fact]
    public async Task Captions_that_change_later_wait_for_a_full_recheck_whoever_uploaded_the_video()
    {
        using var rig = WithSides();
        rig.Bytes("ours.mp4", 3_100, 3);
        Temp.Write(rig.Root, "ours.ar.srt", Srt);
        await rig.SettleAsync();
        Assert.Equal((2, 2), (rig.Queue.Items.Count, rig.Site.Sides));
        foreach (var name in new[] { "there", "ours" }) Temp.Write(rig.Root, name + ".ar.srt", Srt + "\n2\n00:00:03,000 --> 00:00:04,000\nرب العالمين\n");
        await GoesOnAsync(rig);
        Assert.Equal((2, 2), (rig.Queue.Items.Count, rig.Site.Sides));
        rig.Folders.FullRecheck();
        await rig.RunAsync();
        Assert.Equal(2, rig.View.Pair.Result!.SideFiles.Files);
        // Captions and thumbnail of the one, captions of the other
        Assert.Equal((4, 5), (rig.Queue.Items.Count, rig.Site.Sides));
        await GoesOnAsync(rig);
        Assert.Equal((4, 5), (rig.Queue.Items.Count, rig.Site.Sides));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task A_crash_around_queueing_captions_neither_loses_them_nor_sends_them_twice(bool before, bool full)
    {
        using var rig = WithSides();
        void Crash() => throw new OutOfMemoryException("The app ended here");
        if (before) rig.Folders.BeforeAdding = Crash;
        else rig.Folders.AfterAdding = Crash;
        await rig.Folders.TickAsync();
        Assert.Single(rig.Unexpected);
        rig.Unexpected.Clear();
        Assert.Equal(before ? 0 : 1, rig.Queue.Items.Count);
        rig.Close();
        rig.Open();
        if (full) rig.Folders.FullRecheck();
        await rig.RunAsync();
        await GoesOnAsync(rig);
        Assert.Single(rig.Queue.Items);
        Assert.Equal(2, rig.Site.Sides);
    }

    [Fact]
    public async Task Captions_that_wait_when_the_folder_moves_are_sent_from_where_it_is_now()
    {
        using var rig = WithSides();
        await rig.Folders.TickAsync();
        Assert.Single(rig.Queue.Items);
        var moved = Path.Combine(rig.Root, "moved");
        Directory.CreateDirectory(moved);
        foreach (var file in Directory.GetFiles(rig.Root)) System.IO.File.Move(file, Path.Combine(moved, Path.GetFileName(file)));
        await rig.Folders.EditAsync(rig.View.Pair.Id, rig.View.Pair.Channel, moved, true, rig.View.Pair.Choices);
        await rig.RunAsync();
        await GoesOnAsync(rig);
        Assert.Equal((moved, ItemPhase.Done), (Path.GetDirectoryName(rig.Queue.Items.Single().Video.Path), rig.Queue.Items.Single().Phase));
        Assert.Equal((2, 0), (rig.Site.Sides, rig.View.Failed));
    }

    [Fact]
    public async Task A_video_deleted_on_the_site_comes_back_only_when_a_person_says_so()
    {
        using var rig = new Rig();
        rig.Bytes("a.mp4", 3_000, 1);
        rig.Bytes("b.mp4", 3_100, 2);
        rig.Pair();
        await rig.SettleAsync();
        foreach (var item in rig.Site.Items) item.Is = "deleted";
        await rig.RegularAsync();
        rig.Folders.FullRecheck();
        await rig.SettleAsync();
        Assert.Equal(2, rig.Site.Made.Count);
        Assert.Equal((2, 0), (rig.View.ToDecide, rig.View.Uploaded));

        rig.Folders.Decide(rig.View.Pair.Id, ["a.mp4"], upload: true);
        rig.Folders.Decide(rig.View.Pair.Id, ["b.mp4"], upload: false);
        await rig.SettleAsync();
        // The first two go up side by side; the one that was asked for is the third
        Assert.Equal((3, "a.mp4"), (rig.Site.Made.Count, rig.Site.Made[2]));
        rig.Folders.FullRecheck();
        await rig.SettleAsync();
        Assert.Equal((1, 0, 1), (rig.View.Uploaded, rig.View.ToDecide, rig.View.LeftOut));
        Assert.Equal(3, rig.Site.Made.Count);
    }

    [Fact]
    public async Task A_deleted_video_is_also_refused_when_only_the_site_knows_about_it()
    {
        using var rig = new Rig();
        rig.Pair();
        await rig.SettleAsync();
        // After the first check: a file that another computer imported and somebody deleted
        rig.Site.Has(Channel, rig.Bytes("a.mp4", 3_000, 1), "deleted");
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Empty(rig.Site.Made);
        Assert.Equal((1, 0), (rig.View.ToDecide, rig.View.Failed));
        Assert.Equal(FolderFileState.Deleted, rig.File("a.mp4").State);
        Assert.Empty(rig.Queue.Items);
    }

    [Fact]
    public async Task A_changed_video_file_is_a_persons_to_decide_and_a_touched_one_is_not()
    {
        using var rig = new Rig();
        rig.Bytes("changed.mp4", 3_000, 1);
        rig.Bytes("touched.mp4", 3_100, 2);
        rig.Pair();
        await rig.SettleAsync();
        rig.Bytes("changed.mp4", 3_500, 9);
        File.SetLastWriteTimeUtc(rig.At("touched.mp4"), DateTime.UtcNow.AddHours(1));
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal(FolderFileState.Changed, rig.File("changed.mp4").State);
        Assert.Equal(FolderFileState.OnChannel, rig.File("touched.mp4").State);
        rig.Folders.FullRecheck();
        await rig.SettleAsync();
        Assert.Equal(2, rig.Site.Made.Count);
        Assert.Equal(1, rig.View.Pair.Result!.Changed.Files);

        rig.Folders.Decide(rig.View.Pair.Id, ["changed.mp4"], upload: true);
        await rig.SettleAsync();
        Assert.Equal(3, rig.Site.Items.Count);
        Assert.Equal((2, 0), (rig.View.Uploaded, rig.View.ToDecide));
    }

    [Fact]
    public async Task Two_computers_with_one_folder_upload_each_video_once()
    {
        var site = new Site();
        using var one = new Rig(site);
        using var two = new Rig(site);
        for (var i = 0; i < 6; i++)
        {
            one.Bytes($"lesson-{i}.mp4", 3_000 + i, i);
            File.Copy(one.At($"lesson-{i}.mp4"), two.At($"copy {i}.mp4"));
        }
        one.Pair();
        two.Pair();
        await Task.WhenAll(one.SettleAsync(), two.SettleAsync());
        await Task.WhenAll(one.RegularAsync(), two.RegularAsync());
        Assert.Equal(6, site.Made.Count);
        foreach (var rig in new[] { one, two })
            foreach (var item in rig.Queue.Items.Where(i => i.Phase != ItemPhase.Done)) Assert.Fail(rig.Queue.LogText(item.Id));
        // Each went up whole and once, also where both had the same upload open
        Assert.Equal((6, 6), (one.View.Uploaded, two.View.Uploaded));
        Assert.Equal((0, 0), (one.View.Failed, two.View.Failed));
    }

    [Fact]
    public async Task Twenty_thousand_files_are_checked_by_their_names_alone()
    {
        using var rig = new Rig { Gate = new() };
        const int count = 20_000;
        for (var i = 0; i < count; i++)
        {
            if (i % 500 == 0) Directory.CreateDirectory(rig.At($"set-{i / 500:00}"));
            File.WriteAllBytes(rig.At($"set-{i / 500:00}/lesson-{i:00000}.mp4"), [1, 2, (byte)i, (byte)(i >> 8)]);
        }
        rig.Pair();
        var watch = Stopwatch.StartNew();
        await rig.Folders.TickAsync();
        Assert.Equal(count, rig.View.Pair.Result!.New.Files);
        Assert.Empty(rig.Hashed);
        rig.Clock.Pass(TimeSpan.FromSeconds(61));
        await rig.Folders.TickAsync();
        Assert.Equal(count, rig.Queue.Items.Count);
        Assert.Equal(count, rig.View.Waiting);
        Assert.Empty(rig.Hashed);
        var first = watch.Elapsed;
        watch.Restart();
        rig.Clock.Pass(TimeSpan.FromMinutes(16));
        await rig.Folders.TickAsync();
        Assert.Equal(count, rig.Queue.Items.Count);
        // Generous: it takes seconds, and a machine that does other work must not turn it red
        Assert.True(first < TimeSpan.FromMinutes(4), $"The first check and adding took {first}");
        Assert.True(watch.Elapsed < TimeSpan.FromMinutes(1), $"The regular check took {watch.Elapsed}");
    }

    [Fact]
    public async Task A_site_from_before_channel_folders_gets_nothing()
    {
        using var rig = new Rig();
        rig.Site.Old = true;
        rig.Bytes("a.mp4", 3_000, 1);
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal(FolderProblem.ServerOld, rig.View.Problem);
        Assert.DoesNotContain(rig.Site.Calls, c => c.Method == "POST");
        rig.Site.Old = false;
        await rig.PassAsync(TimeSpan.FromMinutes(16));
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal(["a.mp4"], rig.Site.Made);
    }

    [Fact]
    public async Task What_waited_in_the_queue_waits_until_the_site_said_it_knows_deleted_videos()
    {
        using var rig = new Rig { Gate = new() };
        rig.Bytes("a.mp4", 3_000, 1);
        rig.Pair();
        await rig.SettleAsync();
        rig.Close();
        rig.Gate = null;
        rig.Site.Items.Clear();
        rig.Site.Old = true;
        rig.Open();
        await rig.SettleAsync();
        Assert.Empty(rig.Site.Made);
        Assert.True(rig.Queue.Items.Single().HeldByFolder);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "unauthorized", FolderProblem.SignedOut)]
    [InlineData(HttpStatusCode.Forbidden, "forbidden", FolderProblem.NoPermission)]
    [InlineData(HttpStatusCode.NotFound, "channel_not_found", FolderProblem.ChannelGone)]
    public async Task A_channel_that_no_longer_takes_files_stops_the_pair_and_not_each_file(HttpStatusCode status, string code, FolderProblem problem)
    {
        using var rig = new Rig();
        rig.Bytes("a.mp4", 3_000, 1);
        rig.Bytes("b.mp4", 3_100, 2);
        rig.Pair();
        await rig.RunAsync();
        rig.Site.RefuseItems = (status, code);
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal(problem, rig.View.Problem);
        Assert.Equal((2, 0), (rig.View.Waiting, rig.View.Failed));

        rig.Site.RefuseItems = null;
        rig.Folders.CheckNow(rig.View.Pair.Id);
        await rig.PassAsync(TimeSpan.FromSeconds(31));
        Assert.Equal((FolderProblem.None, 2), (rig.View.Problem, rig.View.Uploaded));
    }

    [Fact]
    public async Task A_deleted_channel_is_told_before_a_long_check()
    {
        using var rig = new Rig();
        rig.Bytes("a.mp4", 3_000, 1);
        rig.Site.GoneChannels.Add(Channel);
        var pair = rig.Pair();
        await rig.RunAsync();
        Assert.Equal(FolderProblem.ChannelGone, rig.View.Problem);
        Assert.Equal(0, rig.View.Files);
        await rig.Folders.EditAsync(pair.Id, new ImportChannel("ch2", "Seerah", null, null), rig.Root, true, new());
        await rig.SettleAsync();
        Assert.Equal((FolderProblem.None, "ch2"), (rig.View.Problem, rig.Site.Items.Single().Channel));
    }

    [Fact]
    public async Task Another_channel_starts_from_the_first_check_and_leaves_the_old_one_alone()
    {
        using var rig = new Rig();
        rig.Bytes("a.mp4", 3_000, 1);
        rig.Site.Has("ch2", rig.Bytes("b.mp4", 3_100, 2));
        var pair = rig.Pair();
        await rig.SettleAsync();
        await rig.Folders.EditAsync(pair.Id, new ImportChannel("ch2", "Seerah", null, null), rig.Root, true, new());
        await rig.RunAsync();
        Assert.Equal((true, 1, 1), (rig.View.Pair.Result!.First, rig.View.Pair.Result.New.Files, rig.View.Pair.Result.There.Files));
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal(2, rig.Site.Items.Count(i => i is { Channel: "ch2", Is: "there" }));
        Assert.Equal(2, rig.Site.Items.Count(i => i is { Channel: Channel, Is: "there" }));
        Assert.Equal(2, rig.View.Uploaded);
    }

    [Fact]
    public async Task A_paused_pair_holds_what_waits_and_finishes_what_goes_up()
    {
        using var rig = new Rig { Gate = new() };
        for (var i = 0; i < 5; i++) rig.Bytes($"{i}.mp4", 3_000 + i, i);
        var pair = rig.Pair(askTitles: false);
        await rig.SettleAsync();
        Assert.Equal(3, rig.Queue.Items.Count(i => i.Phase == ItemPhase.Running));
        await rig.Folders.PauseAsync(pair.Id);
        rig.Gate.SetResult();
        rig.Gate = null;
        await rig.DrainAsync();
        Assert.Equal((3, 2), (rig.Queue.Items.Count(i => i.Phase == ItemPhase.Done), rig.Queue.Items.Count(i => i.HeldByFolder)));
        rig.Bytes("later.mp4", 4_000, 9);
        await rig.RegularAsync();
        Assert.Equal((3, 5), (rig.View.Uploaded, rig.View.Files));
        rig.Folders.Resume(pair.Id);
        await rig.SettleAsync();
        Assert.Equal(6, rig.View.Uploaded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Removing_a_pair_finishes_the_queue_or_empties_it_and_touches_nothing_else(bool finish)
    {
        using var rig = new Rig();
        rig.Bytes("up.mp4", 3_000, 1);
        var pair = rig.Pair();
        await rig.SettleAsync();
        rig.Gate = new();
        rig.Bytes("waits.mp4", 3_100, 2);
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        var before = Snapshot(rig.Root);
        Assert.Equal(1, rig.Folders.InQueue(pair.Id));
        await rig.Folders.RemoveAsync(pair.Id, finish);
        rig.Gate.TrySetResult();
        rig.Gate = null;
        await rig.DrainAsync();
        Assert.Empty(rig.Folders.Pairs());
        Assert.Equal(finish ? ["up.mp4", "waits.mp4"] : ["up.mp4"], rig.Site.Made.Order());
        Assert.All(rig.Site.Items, i => Assert.Equal("there", i.Is));
        Assert.Equal(before, Snapshot(rig.Root));
        rig.Close();
        rig.Open();
        Assert.Empty(rig.Folders.Pairs());
    }

    [Fact]
    public async Task What_a_person_takes_out_of_the_queue_stays_out_until_they_say_otherwise()
    {
        using var rig = new Rig { Gate = new() };
        rig.Bytes("a.mp4", 3_000, 1);
        rig.Pair();
        await rig.SettleAsync();
        rig.Queue.Remove(rig.Queue.Items.Single().Id);
        rig.Gate.TrySetResult();
        rig.Gate = null;
        await rig.RegularAsync();
        rig.Folders.FullRecheck();
        await rig.SettleAsync();
        Assert.Empty(rig.Site.Made);
        Assert.Equal((FolderFileState.TakenOut, 1), (rig.File("a.mp4").State, rig.View.ToDecide));
        rig.Folders.Decide(rig.View.Pair.Id, ["a.mp4"], upload: true);
        await rig.SettleAsync();
        Assert.Equal(["a.mp4"], rig.Site.Made);
    }

    [Fact]
    public async Task A_folder_that_shares_files_with_another_pair_is_refused()
    {
        using var rig = new Rig();
        Directory.CreateDirectory(rig.At("inner"));
        var pair = rig.Pair(rig.Root);
        Assert.Equal((pair.Id, FolderOverlap.Same), (rig.Folders.Overlapping(rig.Root + Path.DirectorySeparatorChar)!.Value.Pair.Id, rig.Folders.Overlapping(rig.Root)!.Value.How));
        Assert.Equal(FolderOverlap.Inside, rig.Folders.Overlapping(rig.At("inner"))!.Value.How);
        Assert.Equal(FolderOverlap.Around, rig.Folders.Overlapping(Path.GetDirectoryName(rig.Root)!)!.Value.How);
        Assert.Null(rig.Folders.Overlapping(rig.Root + "-2"));
        Assert.Null(rig.Folders.Overlapping(rig.Root, except: pair.Id));
        if (!OperatingSystem.IsLinux()) Assert.Equal(FolderOverlap.Same, rig.Folders.Overlapping(rig.Root.ToUpperInvariant())!.Value.How);
        if (!OperatingSystem.IsWindows())
        {
            var link = rig.Root + "-link";
            Directory.CreateSymbolicLink(link, rig.Root);
            Assert.Equal(FolderOverlap.Inside, rig.Folders.Overlapping(Path.Combine(link, "inner"))!.Value.How);
            Directory.Delete(link);
        }
        Assert.Throws<InvalidOperationException>(() => rig.Pair(rig.At("inner")));
        await rig.RunAsync();
    }

    [Fact]
    public async Task Subfolders_are_left_out_when_the_pair_says_so()
    {
        using var rig = new Rig();
        rig.Bytes("a.mp4", 3_000, 1);
        rig.Bytes("inner/b.mp4", 3_100, 2);
        rig.Pair(subfolders: false);
        await rig.SettleAsync();
        Assert.Equal(["a.mp4"], rig.Site.Made);
    }

    [Fact]
    public async Task The_earlier_folders_are_offered_and_their_uploaded_mark_is_not_believed()
    {
        using var rig = new Rig();
        rig.Bytes("approved.mp4", 3_000, 1);
        rig.Site.Has(Channel, rig.Bytes("on the channel.mp4", 3_100, 2));
        var database = Path.Combine(Temp.Folder(), "filescan.db");
        using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            // As the earlier app wrote it: everything approved ends as "Uploaded" (4), though nothing was sent
            command.CommandText = """
                CREATE TABLE ChannelWatches (Id TEXT, ChannelName TEXT, WatchPath TEXT, IsActive INTEGER, IncludeSubdirectories INTEGER, CreatedAt TEXT);
                CREATE TABLE ScannedVideoFiles (Id TEXT, FilePath TEXT, ImportStatus INTEGER);
                INSERT INTO ChannelWatches VALUES ('1', 'Friday lessons', $folder, 1, 1, '2026-01-01'), ('2', 'Old', '/somewhere/else', 0, 0, '2026-01-02');
                INSERT INTO ScannedVideoFiles VALUES ('1', $file, 4);
                """;
            command.Parameters.AddWithValue("$folder", rig.Root);
            command.Parameters.AddWithValue("$file", rig.At("approved.mp4"));
            command.ExecuteNonQuery();
        }
        var before = Temp.Sha(database);
        var offered = rig.Folders.Offered(database);
        Assert.Equal([new(rig.Root, "Friday lessons", true), new("/somewhere/else", "Old", false)], offered);
        rig.Folders.Dismiss(offered[1]);
        Assert.Equal([rig.Root], rig.Folders.Offered(database).Select(w => w.Folder));

        rig.Pair(offered[0].Folder, subfolders: offered[0].Subfolders);
        Assert.Empty(rig.Folders.Offered(database));
        await rig.RunAsync();
        Assert.Equal((1, 1), (rig.View.Pair.Result!.New.Files, rig.View.Pair.Result.There.Files));
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal(["approved.mp4"], rig.Site.Made);
        Assert.Equal(before, Temp.Sha(database));
    }

    [Fact]
    public async Task The_folder_itself_tells_that_a_file_came()
    {
        using var rig = new Rig();
        rig.Pair();
        await rig.SettleAsync();
        rig.Close();
        var api = new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("tok"), rig.Site);
        using var queue = new ImportQueue(Path.Combine(Temp.Folder(), "queue.json"), [new ScriptedStep(ImportStepKind.Hash)]);
        using var folders = new FolderPairs(Path.Combine(Temp.Folder(), "folders.db"), queue, api);
        folders.Add(new ImportChannel(Channel, "Friday lessons", null, null), rig.Root, true, new());
        folders.Start();
        await Temp.WaitUntil(() => folders.Pairs().Single() is { Pair.FirstCheckDone: true, IsChecking: false });
        rig.Bytes("came.mp4", 3_000, 1);
        await Temp.WaitUntil(() => folders.Pairs().Single().Waiting == 1);
        rig.Open();
    }

    // ---------------------------------------------------------------- How far a reading is

    private const int Whole = 6_000_000;

    /// <summary>Four files of a size the channel has with another content, so each is read whole. The second one stops in the middle.</summary>
    private static (Rig Rig, CountingDisk Disk, ConcurrentQueue<FolderProgress.Reading> Told) FourToRead()
    {
        var disk = new CountingDisk();
        var rig = new Rig { Disk = disk };
        rig.Close();
        rig.Open();
        for (var n = 1; n <= 4; n++) rig.Bytes(n + ".mp4", Whole, n);
        rig.Site.Has(Channel, rig.At("1.mp4"), sha: new string('a', 64)).Name = "another.mp4";
        disk.Stop = ("2.mp4", 3 << 20);
        return (rig, disk, Follow(rig));
    }

    private static ConcurrentQueue<FolderProgress.Reading> Follow(Rig rig)
    {
        var told = new ConcurrentQueue<FolderProgress.Reading>();
        rig.Folders.Changed += _ =>
        {
            if (rig.Folders.Pairs() is [{ Progress: FolderProgress.Reading reading }]) told.Enqueue(reading);
        };
        return told;
    }

    private static void GoesOnlyForward(IReadOnlyCollection<FolderProgress.Reading> told, int videos, long bytes)
    {
        Assert.NotEmpty(told);
        Assert.All(told, r => Assert.Equal((videos, bytes), (r.Videos, r.Total.Bytes)));
        Assert.Equal(told.Select(r => r.Done.Bytes).Order(), told.Select(r => r.Done.Bytes));
        Assert.Equal(told.Select(r => r.Video).Order(), told.Select(r => r.Video));
    }

    [Fact]
    public async Task A_pause_keeps_how_far_a_reading_was_and_the_file_goes_on_from_there()
    {
        var (rig, disk, told) = FourToRead();
        using var _ = rig;
        var pair = rig.Pair();
        var check = rig.Folders.TickAsync();
        await disk.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await rig.Folders.PauseAsync(pair.Id);
        await check;
        Assert.Equal((2, 4), (told.Last().Video, told.Last().Videos));

        disk.Stop = null;
        var before = told.Count;
        rig.Folders.Resume(pair.Id);
        await rig.RunAsync();
        Assert.True(rig.View.CountsKnown);
        Assert.Equal(2, told.Skip(before).First().Video);
        Assert.True(told.Skip(before).First().Done.Bytes >= Whole + (3 << 20), "not from the beginning of the second file");
        GoesOnlyForward(told, 4, 4L * Whole);
        Assert.Equal(4, told.Last().Video);
        // Once through, and its first and last MiB; the end of the check opens it once more
        Assert.InRange(disk.Read["2.mp4"], Whole, Whole + (3 << 20));
        Assert.All(rig.Folders.Files(pair.Id, _ => true), f => Assert.Equal(Temp.Sha(rig.At(f.Path)), f.Sha256));
    }

    [Fact]
    public async Task A_restart_counts_the_files_that_were_read_before_it()
    {
        var (rig, disk, told) = FourToRead();
        using var _ = rig;
        rig.Pair();
        var check = rig.Folders.TickAsync();
        await disk.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        rig.Close();
        await check;
        disk.Stop = null;
        rig.Open();
        var after = Follow(rig);
        await rig.RunAsync();
        Assert.Equal((2, 4), (after.First().Video, told.First().Videos));
        // The second file is read again from its beginning: how far it was is known only while the app is open
        Assert.Equal(Whole, after.First().Done.Bytes);
        GoesOnlyForward(after, 4, 4L * Whole);
        Assert.Single(rig.Hashed, "1.mp4");
    }

    [Fact]
    public async Task A_file_that_was_replaced_during_the_pause_is_read_from_its_beginning()
    {
        var (rig, disk, _) = FourToRead();
        using var __ = rig;
        var pair = rig.Pair();
        var check = rig.Folders.TickAsync();
        await disk.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await rig.Folders.PauseAsync(pair.Id);
        await check;
        disk.Stop = null;
        rig.Bytes("2.mp4", Whole, 99);
        File.SetLastWriteTimeUtc(rig.At("2.mp4"), DateTime.UtcNow.AddMinutes(-3));
        rig.Folders.Resume(pair.Id);
        await rig.RunAsync();
        Assert.Equal(Temp.Sha(rig.At("2.mp4")), rig.File("2.mp4").Sha256);
    }

    [Fact]
    public async Task Changed_files_that_are_read_again_keep_their_count_across_a_pause()
    {
        var disk = new CountingDisk();
        using var rig = new Rig { Disk = disk };
        rig.Close();
        rig.Open();
        for (var n = 1; n <= 3; n++) rig.Bytes(n + ".mp4", Whole, n);
        var pair = rig.Pair(askTitles: false);
        await rig.SettleAsync();
        await rig.RegularAsync();
        Assert.Equal(3, rig.View.Uploaded);
        for (var n = 1; n <= 3; n++) File.SetLastWriteTimeUtc(rig.At(n + ".mp4"), DateTime.UtcNow.AddMinutes(-n));
        rig.Clock.Pass(TimeSpan.FromMinutes(16));
        await rig.RunAsync();
        disk.Stop = ("2.mp4", 3 << 20);
        disk.Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var told = Follow(rig);
        rig.Clock.Pass(TimeSpan.FromSeconds(61));
        var check = rig.Folders.TickAsync();
        await disk.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await rig.Folders.PauseAsync(pair.Id);
        await check;
        disk.Stop = null;
        rig.Folders.Resume(pair.Id);
        await rig.RunAsync();
        GoesOnlyForward(told, 3, 3L * Whole);
        Assert.Equal((3, 0), (rig.View.Uploaded, rig.View.ToDecide));
    }
}
