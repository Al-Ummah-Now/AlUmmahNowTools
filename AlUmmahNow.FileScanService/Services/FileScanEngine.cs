using AlUmmahNow.Data.Database;
using AlUmmahNow.Data.Models.FileScanning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Security.Cryptography;
using System.Text;

namespace AlUmmahNow.FileScanService.Services
{
    /// <summary>
    /// Main file scanning engine that processes directories and files
    /// </summary>
    public class FileScanEngine : IFileScanEngine
    {
        private readonly ILogger<FileScanEngine> _logger;
        private readonly ImportDbContext _dbContext;
        private readonly IHashCalculator _hashCalculator;
        private readonly IMetadataExtractor _metadataExtractor;
        
        private static readonly string[] VideoExtensions = { ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".m4v", ".flv", ".webm" };
        private static readonly string[] ThumbnailExtensions = { ".jpg", ".jpeg", ".png", ".webp", ".bmp" };

        private static bool IsReparsePoint(FileSystemInfo info) =>
            (info.Attributes & FileAttributes.ReparsePoint) != 0;

        private static bool IsFinishedVideo(FileInfo file, string root) =>
            !IsReparsePoint(file) && VideoExtensions.Contains(file.Extension.ToLowerInvariant()) && !AlUmmahNow.ToolsCore.Import.UnfinishedDownloads.IsAt(file.FullName, root);

        public event EventHandler<ScanProgressEventArgs>? ProgressChanged;

        public FileScanEngine(
            ILogger<FileScanEngine> logger,
            ImportDbContext dbContext,
            IHashCalculator hashCalculator,
            IMetadataExtractor metadataExtractor)
        {
            _logger = logger;
            _dbContext = dbContext;
            _hashCalculator = hashCalculator;
            _metadataExtractor = metadataExtractor;
        }

        public async Task ProcessScanAsync(ScanSession scanSession, CancellationToken cancellationToken)
        {
            if (!Directory.Exists(scanSession.RootPath))
            {
                throw new DirectoryNotFoundException($"Scan root directory not found: {scanSession.RootPath}");
            }

            _logger.LogInformation("Starting scan of {RootPath}", scanSession.RootPath);

            // Phase 1: Count directories for progress tracking
            await UpdateScanProgress(scanSession, "Analyzing directory structure...", 0, 0, 0, 0);
            var totalDirectories = await CountDirectoriesAsync(scanSession.RootPath, cancellationToken);

            _logger.LogDebug("Updating scan session {SessionId} with total directories count: {TotalDirectories}",
                scanSession.Id, totalDirectories);
            scanSession.TotalDirectories = totalDirectories;
            await _dbContext.SaveChangesAsync(cancellationToken);
            _logger.LogDebug("Scan session {SessionId} updated successfully with {TotalDirectories} directories",
                scanSession.Id, totalDirectories);

            // Phase 2: Scan directories and files
            var directoryQueue = new Queue<(DirectoryInfo dir, int depth, string channelName, Guid? parentChannelId)>();
            var rootDir = new DirectoryInfo(scanSession.RootPath);
            
            // Determine initial scanning strategy
            var rootFiles = rootDir.GetFiles()
                .Where(f => IsFinishedVideo(f, scanSession.RootPath))
                .ToArray();
            
            var subdirectories = rootDir.GetDirectories()
                .Where(d => !IsReparsePoint(d) && !d.Name.StartsWith(".") && !d.Name.StartsWith("_") && !AlUmmahNow.ToolsCore.Import.UnfinishedDownloads.IsFolder(d.Name))
                .ToArray();

            if (rootFiles.Length > 0 && subdirectories.Length == 0)
            {
                // Single channel scenario - treat root as one channel
                directoryQueue.Enqueue((rootDir, 0, rootDir.Name, null));
            }
            else if (rootFiles.Length > 0)
            {
                // Mixed content - create root channel and scan subdirectories
                directoryQueue.Enqueue((rootDir, 0, "Root", null));
                foreach (var subdir in subdirectories)
                {
                    directoryQueue.Enqueue((subdir, 1, subdir.Name, null));
                }
            }
            else
            {
                // Multi-channel scenario - each subdirectory is a channel
                foreach (var subdir in subdirectories)
                {
                    directoryQueue.Enqueue((subdir, 0, subdir.Name, null));
                }
            }

            var processedDirectories = 0;
            var totalFilesFound = 0;
            var channels = new Dictionary<string, ScannedChannel>();

            while (directoryQueue.Count > 0 && !cancellationToken.IsCancellationRequested)
            {
                var (currentDir, depth, channelName, parentChannelId) = directoryQueue.Dequeue();
                processedDirectories++;

                var progress = (double)processedDirectories / totalDirectories * 80; // Reserve 20% for duplicate detection
                await UpdateScanProgress(scanSession, $"Scanning: {GetDisplayPath(currentDir.FullName)}", progress, totalFilesFound, processedDirectories, totalDirectories);

                try
                {
                    // Get or create channel
                    if (!channels.TryGetValue(channelName, out var channel))
                    {
                        channel = await GetOrCreateChannelAsync(scanSession.Id, channelName, currentDir.FullName, depth, parentChannelId);
                        channels[channelName] = channel;
                    }

                    // Scan files in current directory
                    var videoFiles = currentDir.GetFiles()
                        .Where(f => IsFinishedVideo(f, scanSession.RootPath))
                        .ToArray();

                    foreach (var videoFile in videoFiles)
                    {
                        if (cancellationToken.IsCancellationRequested) break;

                        await ProcessVideoFileAsync(scanSession.Id, channel, videoFile, cancellationToken);
                        totalFilesFound++;
                        
                        // Report progress with current file
                        await UpdateScanProgress(scanSession, $"Scanning: {GetDisplayPath(currentDir.FullName)}", progress, totalFilesFound, processedDirectories, totalDirectories, videoFile.Name);
                    }

                    // Queue subdirectories
                    var subdirs = currentDir.GetDirectories()
                        .Where(d => !IsReparsePoint(d) && !d.Name.StartsWith(".") && !d.Name.StartsWith("_") && !AlUmmahNow.ToolsCore.Import.UnfinishedDownloads.IsFolder(d.Name));

                    foreach (var subdir in subdirs)
                    {
                        // For multi-level structures, continue with same channel name but track depth
                        directoryQueue.Enqueue((subdir, depth + 1, channelName, channel.Id));
                    }

                    // Update channel statistics
                    await UpdateChannelStatisticsAsync(channel.Id);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (UnauthorizedAccessException ex)
                {
                    _logger.LogWarning("Access denied to directory {Directory}: {Error}", currentDir.FullName, ex.Message);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error scanning directory {Directory}", currentDir.FullName);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Phase 3: Detect duplicates
            await UpdateScanProgress(scanSession, "Detecting duplicates...", 85, totalFilesFound, processedDirectories, totalDirectories);
            await DetectDuplicatesAsync(scanSession.Id, cancellationToken);

            // Phase 4: Update final statistics
            await UpdateScanProgress(scanSession, "Finalizing scan results...", 95, totalFilesFound, processedDirectories, totalDirectories);
            scanSession.FilesFound = totalFilesFound;
            scanSession.DirectoriesProcessed = processedDirectories;

            // Calculate total size
            _logger.LogDebug("Calculating total size for scan session {SessionId}", scanSession.Id);
            var totalSize = await _dbContext.ScannedVideoFiles
                .Where(f => f.ScanSessionId == scanSession.Id)
                .SumAsync(f => f.FileSize, cancellationToken);

            _logger.LogDebug("Persisting final scan statistics for session {SessionId}: {FileCount} files, {TotalSize} bytes",
                scanSession.Id, totalFilesFound, totalSize);
            scanSession.TotalSize = totalSize;
            await _dbContext.SaveChangesAsync(cancellationToken);
            _logger.LogDebug("Final scan statistics saved for session {SessionId}", scanSession.Id);

            _logger.LogInformation("Scan completed. Found {FileCount} files in {DirectoryCount} directories",
                totalFilesFound, processedDirectories);
        }

        private async Task<int> CountDirectoriesAsync(string rootPath, CancellationToken cancellationToken)
        {
            return await Task.Run(() =>
            {
                var count = 0;
                var stack = new Stack<DirectoryInfo>();
                stack.Push(new DirectoryInfo(rootPath));

                while (stack.Count > 0 && !cancellationToken.IsCancellationRequested)
                {
                    var currentDir = stack.Pop();
                    count++;

                    try
                    {
                        var subdirs = currentDir.GetDirectories()
                            .Where(d => !d.Name.StartsWith(".") && !d.Name.StartsWith("_") && !AlUmmahNow.ToolsCore.Import.UnfinishedDownloads.IsFolder(d.Name));

                        foreach (var subdir in subdirs)
                        {
                            stack.Push(subdir);
                        }
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // Skip directories we can't access
                    }
                    catch (DirectoryNotFoundException)
                    {
                        // Skip directories that no longer exist
                    }
                }

                return count;
            }, cancellationToken);
        }

        private async Task<ScannedChannel> GetOrCreateChannelAsync(Guid scanSessionId, string channelName, string path, int depth, Guid? parentChannelId)
        {
            var existingChannel = await _dbContext.ScannedChannels
                .FirstOrDefaultAsync(c => c.ScanSessionId == scanSessionId && c.Name == channelName);

            if (existingChannel != null)
                return existingChannel;

            var rootPath = await _dbContext.ScanSessions
                .Where(s => s.Id == scanSessionId)
                .Select(s => s.RootPath)
                .FirstAsync();

            var relativePath = Path.GetRelativePath(rootPath, path);

            var channel = new ScannedChannel
            {
                ScanSessionId = scanSessionId,
                Name = channelName,
                Path = path,
                RelativePath = relativePath,
                DepthLevel = depth,
                ParentChannelId = parentChannelId,
                DirectoryExists = Directory.Exists(path)
            };

            _logger.LogDebug("Creating new channel '{ChannelName}' for session {SessionId} at depth {Depth}",
                channelName, scanSessionId, depth);
            _dbContext.ScannedChannels.Add(channel);
            await _dbContext.SaveChangesAsync();
            _logger.LogDebug("Channel '{ChannelName}' created with ID {ChannelId}", channelName, channel.Id);

            return channel;
        }

        private async Task ProcessVideoFileAsync(Guid scanSessionId, ScannedChannel channel, FileInfo videoFile, CancellationToken cancellationToken)
        {
            try
            {
                // Calculate file hash for change detection
                var contentHash = await _hashCalculator.CalculateFileHashAsync(videoFile.FullName, cancellationToken);

                // Check if file already exists in database
                var existingFile = await _dbContext.ScannedVideoFiles
                    .FirstOrDefaultAsync(f => f.ScanSessionId == scanSessionId && f.FilePath == videoFile.FullName, cancellationToken);

                var isNewFile = existingFile == null;
                var hasChanged = !isNewFile && (existingFile.ContentHash != contentHash || existingFile.LastKnownModified != videoFile.LastWriteTime);

                if (!isNewFile && !hasChanged)
                {
                    // File hasn't changed, just update last scanned time. Written directly rather than through the
                    // tracked entity, which would otherwise be saved later by an unrelated SaveChanges and could
                    // then conflict (rowversion) with an import status change made meanwhile.
                    var now = DateTime.UtcNow;
                    await _dbContext.ScannedVideoFiles
                        .Where(f => f.Id == existingFile!.Id)
                        .ExecuteUpdateAsync(u => u
                            .SetProperty(f => f.LastScanned, now)
                            .SetProperty(f => f.FileExists, true), cancellationToken);
                    return;
                }

                // Find associated files
                var thumbnailFile = FindThumbnailForVideo(videoFile);
                var infoFile = FindInfoFileForVideo(videoFile);

                // Extract metadata
                var metadata = await _metadataExtractor.ExtractVideoMetadataAsync(
                    videoFile.FullName, infoFile?.FullName, cancellationToken);

                // Calculate metadata hash
                var metadataContent = $"{metadata.DurationSeconds}|{metadata.Width}|{metadata.Height}|{metadata.Codec}|{metadata.InfoFileContent}";
                if (thumbnailFile != null)
                    metadataContent += $"|{thumbnailFile.Length}|{thumbnailFile.LastWriteTime:O}";
                
                var metadataHash = await _hashCalculator.CalculateContentHashAsync(metadataContent, cancellationToken);

                var scannedFile = existingFile ?? new ScannedVideoFile { ScanSessionId = scanSessionId };

                // Update file information
                scannedFile.FilePath = videoFile.FullName;
                scannedFile.FileName = videoFile.Name;
                scannedFile.Directory = videoFile.DirectoryName ?? string.Empty;
                scannedFile.ChannelName = channel.Name;
                scannedFile.RelativePath = Path.GetRelativePath(
                    await _dbContext.ScanSessions.Where(s => s.Id == scanSessionId).Select(s => s.RootPath).FirstAsync(),
                    videoFile.FullName);
                scannedFile.Extension = videoFile.Extension.ToLowerInvariant();
                scannedFile.FileSize = videoFile.Length;
                scannedFile.CreatedDate = videoFile.CreationTime;
                scannedFile.ModifiedDate = videoFile.LastWriteTime;
                scannedFile.ContentHash = contentHash;
                scannedFile.MetadataHash = metadataHash;
                scannedFile.LastKnownModified = videoFile.LastWriteTime;
                scannedFile.LastScanned = DateTime.UtcNow;
                scannedFile.FileExists = true;

                // Thumbnail information
                if (thumbnailFile != null)
                {
                    scannedFile.ThumbnailPath = thumbnailFile.FullName;
                    scannedFile.ThumbnailSize = thumbnailFile.Length;
                    scannedFile.ThumbnailHash = await _hashCalculator.CalculateFileHashAsync(thumbnailFile.FullName, cancellationToken);
                }

                // Info file information
                if (infoFile != null)
                {
                    scannedFile.InfoFilePath = infoFile.FullName;
                    scannedFile.InfoFileContent = metadata.InfoFileContent;
                    scannedFile.InfoFileHash = metadata.InfoFileHash;
                }

                // Video metadata
                scannedFile.DurationSeconds = metadata.DurationSeconds;
                scannedFile.Width = metadata.Width;
                scannedFile.Height = metadata.Height;
                scannedFile.Bitrate = metadata.Bitrate;
                scannedFile.Codec = metadata.Codec;

                if (isNewFile)
                {
                    scannedFile.FirstScanned = DateTime.UtcNow;
                    _dbContext.ScannedVideoFiles.Add(scannedFile);
                    _logger.LogDebug("Adding new video file to database: {FileName} ({FileSize} bytes)",
                        videoFile.Name, videoFile.Length);
                }
                else
                {
                    _logger.LogDebug("Updating existing video file: {FileName} ({FileSize} bytes)",
                        videoFile.Name, videoFile.Length);
                }

                await SaveScannedFileAsync(cancellationToken);
                _logger.LogTrace("Video file {FileName} persisted successfully with ID {FileId}",
                    videoFile.Name, scannedFile.Id);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing video file {FilePath}", videoFile.FullName);
            }
        }

        /// <summary>
        /// Saves scan results. On SQL Server the row version makes the save fail if the import worker or the UI
        /// changed the row since it was read; the scan only writes the columns it changed (never ImportStatus), so it
        /// takes the current row version and saves again rather than failing the file.
        /// </summary>
        private async Task SaveScannedFileAsync(CancellationToken cancellationToken)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await _dbContext.SaveChangesAsync(cancellationToken);
                    return;
                }
                catch (DbUpdateConcurrencyException ex) when (attempt < 5)
                {
                    foreach (var entry in ex.Entries)
                    {
                        var current = await entry.GetDatabaseValuesAsync(cancellationToken);
                        if (current == null)
                        {
                            // Deleted meanwhile: nothing left to update.
                            entry.State = EntityState.Detached;
                            continue;
                        }
                        entry.OriginalValues.SetValues(current);
                    }
                }
            }
        }

        private FileInfo? FindThumbnailForVideo(FileInfo videoFile)
        {
            var baseFileName = Path.GetFileNameWithoutExtension(videoFile.Name);
            var directory = videoFile.Directory!;

            // Check for thumbnail in same directory
            foreach (var ext in ThumbnailExtensions)
            {
                var thumbnailPath = Path.Combine(directory.FullName, baseFileName + ext);
                if (File.Exists(thumbnailPath))
                {
                    return new FileInfo(thumbnailPath);
                }
            }

            // Check for thumbnail in .thumbs subdirectory
            var thumbsDir = Path.Combine(directory.FullName, ".thumbs");
            if (Directory.Exists(thumbsDir))
            {
                foreach (var ext in ThumbnailExtensions)
                {
                    var thumbnailPath = Path.Combine(thumbsDir, baseFileName + ext);
                    if (File.Exists(thumbnailPath))
                    {
                        return new FileInfo(thumbnailPath);
                    }
                }
            }

            return null;
        }

        private FileInfo? FindInfoFileForVideo(FileInfo videoFile)
        {
            var baseFileName = Path.GetFileNameWithoutExtension(videoFile.Name);
            var infoPath = Path.Combine(videoFile.Directory!.FullName, baseFileName + ".info.json");
            
            return File.Exists(infoPath) ? new FileInfo(infoPath) : null;
        }

        private async Task DetectDuplicatesAsync(Guid scanSessionId, CancellationToken cancellationToken)
        {
            _logger.LogDebug("Starting duplicate detection for session {SessionId}", scanSessionId);

            // Reset duplicate flags
            _logger.LogTrace("Resetting duplicate flags for session {SessionId}", scanSessionId);
            await _dbContext.ScannedVideoFiles
                .Where(f => f.ScanSessionId == scanSessionId)
                .ExecuteUpdateAsync(f => f
                    .SetProperty(p => p.IsDuplicate, false)
                    .SetProperty(p => p.OriginalFileId, (Guid?)null), cancellationToken);

            // Group by content hash and file size
            _logger.LogTrace("Grouping files by content hash and size for session {SessionId}", scanSessionId);
            // EF Core cannot return whole groups from SQL, so find the duplicated (hash, size) keys in the database
            // and group just those files in memory.
            var sessionFiles = _dbContext.ScannedVideoFiles
                .Where(f => f.ScanSessionId == scanSessionId && f.FileExists);
            var duplicateKeys = await sessionFiles
                .GroupBy(f => new { f.ContentHash, f.FileSize })
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToListAsync(cancellationToken);
            var duplicateHashes = duplicateKeys.Select(k => k.ContentHash).Distinct().ToList();
            var keySet = duplicateKeys.ToHashSet();
            var duplicateGroups = (await sessionFiles
                    .AsNoTracking()
                    .Where(f => duplicateHashes.Contains(f.ContentHash))
                    .Select(f => new { f.Id, f.FilePath, f.ContentHash, f.FileSize })
                    .ToListAsync(cancellationToken))
                .GroupBy(f => new { f.ContentHash, f.FileSize })
                .Where(g => keySet.Contains(g.Key))
                .ToList();

            _logger.LogDebug("Found {GroupCount} duplicate groups in session {SessionId}",
                duplicateGroups.Count, scanSessionId);

            var totalDuplicates = 0;
            foreach (var group in duplicateGroups)
            {
                var files = group.OrderBy(f => f.FilePath).ToList();
                var originalId = files[0].Id;
                var duplicateIds = files.Skip(1).Select(f => f.Id).ToList();

                // Mark subsequent files as duplicates (a direct update: it does not touch ImportStatus and cannot
                // conflict with the import worker changing it)
                await _dbContext.ScannedVideoFiles
                    .Where(f => duplicateIds.Contains(f.Id))
                    .ExecuteUpdateAsync(u => u
                        .SetProperty(f => f.IsDuplicate, true)
                        .SetProperty(f => f.OriginalFileId, (Guid?)originalId), cancellationToken);
                totalDuplicates += duplicateIds.Count;
            }

            _logger.LogDebug("Persisted duplicate detection results: {TotalDuplicates} duplicates marked",
                totalDuplicates);
            _logger.LogDebug("Duplicate detection completed for session {SessionId}: {DuplicateCount} duplicates found",
                scanSessionId, totalDuplicates);
        }

        private async Task UpdateChannelStatisticsAsync(Guid channelId)
        {
            _logger.LogTrace("Updating statistics for channel {ChannelId}", channelId);

            var channel = await _dbContext.ScannedChannels.FindAsync(channelId);
            if (channel == null)
            {
                _logger.LogWarning("Channel {ChannelId} not found, skipping statistics update", channelId);
                return;
            }

            _logger.LogTrace("Loading files for channel '{ChannelName}' ({ChannelId})",
                channel.Name, channelId);
            // Untracked: duplicate flags, import status and last-scanned times are written with direct updates,
            // so instances tracked earlier in the scan may hold stale values.
            var files = await _dbContext.ScannedVideoFiles
                .AsNoTracking()
                .Where(f => f.ScanSessionId == channel.ScanSessionId && f.ChannelName == channel.Name && f.FileExists)
                .ToListAsync();

            _logger.LogDebug("Calculating statistics for channel '{ChannelName}': {FileCount} files",
                channel.Name, files.Count);

            channel.TotalFiles = files.Count;
            channel.TotalSize = files.Sum(f => f.FileSize);
            channel.UniqueFiles = files.Count(f => !f.IsDuplicate);
            channel.UniqueSize = files.Where(f => !f.IsDuplicate).Sum(f => f.FileSize);
            channel.DuplicateFiles = files.Count(f => f.IsDuplicate);
            channel.DuplicateSize = files.Where(f => f.IsDuplicate).Sum(f => f.FileSize);
            channel.FilesWithThumbnails = files.Count(f => !string.IsNullOrEmpty(f.ThumbnailPath));
            channel.FilesWithInfo = files.Count(f => !string.IsNullOrEmpty(f.InfoFilePath));
            channel.ReadyForImport = files.Count(f => !f.IsDuplicate && f.ImportStatus == FileImportStatus.NotImported);
            channel.ImportedFiles = files.Count(f => f.ImportStatus == FileImportStatus.Uploaded);
            channel.FailedFiles = files.Count(f => f.ImportStatus == FileImportStatus.Failed);

            if (files.Any())
            {
                channel.AverageFileSize = files.Average(f => f.FileSize);
                channel.LargestFileSize = files.Max(f => f.FileSize);
                channel.SmallestFileSize = files.Min(f => f.FileSize);
                channel.TotalDurationSeconds = files.Where(f => f.DurationSeconds.HasValue).Sum(f => f.DurationSeconds);
            }

            channel.LastUpdated = DateTime.UtcNow;

            _logger.LogDebug("Persisting channel statistics for '{ChannelName}': {UniqueFiles} unique, {Duplicates} duplicates",
                channel.Name, channel.UniqueFiles, channel.DuplicateFiles);
            await _dbContext.SaveChangesAsync();
            _logger.LogTrace("Channel statistics updated successfully for '{ChannelName}'", channel.Name);
        }

        private async Task UpdateScanProgress(ScanSession scanSession, string operation, double progress, int filesFound, int foldersProcessed, int totalFolders, string? currentFile = null)
        {
            _logger.LogTrace("Updating scan progress for session {SessionId}: {Operation} ({Progress}%)",
                scanSession.Id, operation, progress);

            scanSession.CurrentOperation = operation;
            scanSession.ProgressPercentage = progress;
            scanSession.FilesFound = filesFound;
            scanSession.DirectoriesProcessed = foldersProcessed;
            scanSession.LastUpdated = DateTime.UtcNow;

            await _dbContext.SaveChangesAsync();

            _logger.LogTrace("Scan progress persisted for session {SessionId}", scanSession.Id);

            // Raise ProgressChanged event
            ProgressChanged?.Invoke(this, new ScanProgressEventArgs
            {
                SessionId = scanSession.Id,
                CurrentOperation = operation,
                CurrentFile = currentFile,
                ProgressPercentage = progress,
                FilesFound = filesFound,
                FoldersProcessed = foldersProcessed,
                TotalFolders = totalFolders
            });
        }

        private static string GetDisplayPath(string fullPath)
        {
            return fullPath.Length > 80 ? "..." + fullPath.Substring(fullPath.Length - 77) : fullPath;
        }
    }
}