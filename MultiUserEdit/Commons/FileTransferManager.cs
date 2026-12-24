using MultiUserEdit.Commons.Events;
using MultiUserEdit.Commons.Models;
using MultiUserEdit.Networking;
using MultiUserEdit.Settings;
using System.Collections.Concurrent;
using System.IO;
using YukkuriMovieMaker.Commons;

namespace MultiUserEdit.Commons
{
    internal class FileTransferManager
    {
        private const int ChunkSize = 32 * 1024;
        private static readonly TimeSpan TransferTimeout = TimeSpan.FromMinutes(3);

        private static readonly TimeSpan RequestWindow = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan RequestGrace = TimeSpan.FromSeconds(1);

        private const int MaxWindow = 256;
        private const int MaxRelayUploads = 3;
        private static readonly TimeSpan AckPollInterval = TimeSpan.FromMilliseconds(20);
        private static readonly TimeSpan AckStallTimeout = TimeSpan.FromSeconds(30);

        private static readonly TimeSpan AnnouncementLifetime = TimeSpan.FromHours(1);

        private readonly SemaphoreSlim relayUploads = new(MaxRelayUploads);

        private class FileTask
        {
            public string FileName { get; set; } = string.Empty;
            public string FilePath { get; set; } = string.Empty;
            public Guid TransferId { get; set; }
            public long TotalBytes { get; set; }
            public long TransferredBytes { get; set; }
            public string OwnerName { get; set; } = string.Empty;

            private DateTime sampledAt = DateTime.UtcNow;
            private long sampledBytes;
            private double speed;

            public double BytesPerSecond
            {
                get
                {
                    var now = DateTime.UtcNow;
                    var elapsed = (now - sampledAt).TotalSeconds;
                    if (elapsed < 0.5) return speed;

                    var delta = TransferredBytes - sampledBytes;
                    var sample = delta / elapsed;
                    speed = speed <= 0 ? sample : speed * 0.6 + sample * 0.4;

                    sampledAt = now;
                    sampledBytes = TransferredBytes;
                    return speed;
                }
            }
        }

        public Func<Guid, string>? GetUserName { get; set; }

        public Func<string, string?>? FileSendBlockedReason { get; set; }

        private class Announcement(bool isClosed = false)
        {
            public required string FilePath { get; init; }
            public required string FileName { get; init; }
            public required int ExpectedReplies { get; init; }
            public DateTime AnnouncedAt { get; } = DateTime.UtcNow;

            private readonly Lock gate = new();
            private readonly TaskCompletionSource allReplied = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource firstRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly HashSet<Guid> replies = [];
            private readonly HashSet<Guid> requesters = [];
            private bool closed = isClosed;

            public bool TryAddReply(Guid userId, bool needsTransfer)
            {
                lock (gate)
                {
                    if (closed) return false;

                    replies.Add(userId);
                    if (needsTransfer && requesters.Add(userId)) firstRequested.TrySetResult();
                    if (replies.Count >= ExpectedReplies) allReplied.TrySetResult();
                    return true;
                }
            }

            public async Task<(IReadOnlyList<Guid> Requesters, bool HasReplies)> CollectAsync()
            {
                await Task.WhenAny(allReplied.Task, firstRequested.Task, Task.Delay(RequestWindow));
                if (firstRequested.Task.IsCompleted) await Task.WhenAny(allReplied.Task, Task.Delay(RequestGrace));

                lock (gate)
                {
                    closed = true;
                    return ([.. requesters], replies.Count > 0);
                }
            }
        }

        public Func<int>? GetPeerCount { get; set; }

        public Func<IReadOnlyList<Guid>>? GetPeerIds { get; set; }

        public Func<Guid, bool>? PeerHasFileChannel { get; set; }

        public Func<Guid, bool>? IsPeerPresent { get; set; }

        public Func<bool>? KeepsReceivedFiles { get; set; }

        public PeerTransport? Peers { get; set; }

        public Func<Guid, bool>? CanUseDirect { get; set; }

        private const long DirectThreshold = 4L * 1024 * 1024;
        private const long SmallestAskedSize = 1024 * 1024;

        private const long GigaByte = 1024L * 1024 * 1024;

        private static long RelayLimit => MultiUserEditSettings.Default.RelayLimitGigaBytes * GigaByte;

        private static long ReceiveLimit => MultiUserEditSettings.Default.ReceiveLimitGigaBytes * GigaByte;

        private static long ReceiveThreshold
        {
            get
            {
                var settings = MultiUserEditSettings.Default;
                return settings.ConfirmLargeFileReceive
                    ? Math.Min(ReceiveLimit, Math.Max(1, settings.LargeFileConfirmMegaBytes) * 1024L * 1024L)
                    : ReceiveLimit;
            }
        }

        public Action<Guid, Guid, int>? SendChunkAck { get; set; }

        public Action<Guid, Guid>? DeclineTransfer { get; set; }

        public Func<Guid, string, string?>? ReceiveBlockedReason { get; set; }

        private const int MaxChunkSize = 8 * 1024 * 1024;
        private const int MaxChunks = 1 << 20;
        private const int MaxSendChunkSize = 512 * 1024;
        private const long FreeSpaceMargin = 512L * 1024 * 1024;


        private static int ChunkSizeFor(long fileSize)
        {
            var size = ChunkSize;
            while (size < MaxSendChunkSize && fileSize > (long)size * MaxChunks) size *= 2;
            return size;
        }

        private static bool IsPlausible(FileTransferStartEvent evt)
        {
            if (evt.FileSize < 0) return false;
            if (evt.ChunkSize <= 0 || evt.ChunkSize > MaxChunkSize) return false;

            var expectedChunks = evt.FileSize == 0 ? 0 : (evt.FileSize + evt.ChunkSize - 1) / evt.ChunkSize;
            return evt.TotalChunks == expectedChunks && expectedChunks <= MaxChunks;
        }

        private static bool HasRoomFor(long size)
        {
            try
            {
                var root = Path.GetPathRoot(GetSaveDirectory());
                if (string.IsNullOrEmpty(root)) return true;

                return new DriveInfo(root).AvailableFreeSpace >= size + FreeSpaceMargin;
            }
            catch
            {
                return true;
            }
        }

        private static string? HashFile(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSize, FileOptions.SequentialScan);
                return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
            }
            catch
            {
                return null;
            }
        }

        private bool HasHash(string path, string expectedHash)
        {
            var actual = CachedHash(path) ?? RememberHash(path, HashFile(path));
            return actual != null && string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase);
        }

        private string? CachedHash(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists
                    && hashCache.TryGetValue(path, out var cached)
                    && cached.WriteTime == info.LastWriteTimeUtc
                    && cached.Size == info.Length ? cached.Hash : null;
            }
            catch (IOException)
            {
                return null;
            }
        }

        private string? RememberHash(string path, string? hash)
        {
            if (hash == null) return null;
            try
            {
                var info = new FileInfo(path);
                hashCache[path] = (info.LastWriteTimeUtc, info.Length, hash);
            }
            catch (IOException)
            {
            }
            return hash;
        }

        private readonly ConcurrentDictionary<Guid, FileTask> activeUploads = new();
        private readonly ConcurrentDictionary<(string FilePath, Guid UserId), byte> uploadTargets = new();
        private readonly ConcurrentDictionary<Guid, IncomingTransfer> incomingTransfers = new();
        private readonly ConcurrentDictionary<Guid, FileTask> activeDownloads = new();

        private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, int>> acknowledged = new();
        private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<TransferPacer, byte>> pacers = new();

        private readonly ConcurrentDictionary<Guid, Announcement> announcements = new();
        private readonly ConcurrentDictionary<string, byte> announcingPaths = new();
        private readonly ConcurrentDictionary<string, (DateTime WriteTime, long Size, string Hash)> hashCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, bool> sendDecisions = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, (DateTime WriteTime, long Size)> announcedFiles = new(StringComparer.OrdinalIgnoreCase);

        public event Action<string, string>? TransferCompleted;
        public event Action<TransferSummary>? TransferSummaryChanged;

        static FileTransferManager()
        {
            AppDomain.CurrentDomain.ProcessExit += (s, e) => CleanUpTempFiles();
        }

        public static string GetSaveDirectory()
        {
            var baseTempDir = AppDirectories.TemporaryDirectory;
            var dir = Path.Combine(baseTempDir, "MultiUserEdit", "Media");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static readonly ConcurrentDictionary<string, byte> receivedFiles = new(StringComparer.OrdinalIgnoreCase);

        public static void CleanUpTempFiles()
        {
            if (MultiUserEditSettings.Default.StorageMode != FileStorageMode.TemporarySession)
            {
                return;
            }

            foreach (var path in receivedFiles.Keys)
            {
                try { File.Delete(path); } catch { }
            }

            receivedFiles.Clear();
            RemoveEmptyDirectories();
        }

        private static void RemoveEmptyDirectories()
        {
            try
            {
                var dir = GetSaveDirectory();
                if (!Directory.Exists(dir)) return;

                foreach (var subDirectory in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories).OrderByDescending(path => path.Length))
                {
                    try
                    {
                        if (Directory.GetFileSystemEntries(subDirectory).Length == 0) Directory.Delete(subDirectory);
                    }
                    catch { }
                }
            }
            catch
            {
            }
        }

        public static void DeleteAllFiles()
        {
            receivedFiles.Clear();

            try
            {
                var dir = GetSaveDirectory();
                if (Directory.Exists(dir))
                {
                    foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        try { File.Delete(file); } catch { }
                    }

                    foreach (var subDirectory in Directory.GetDirectories(dir))
                    {
                        try { Directory.Delete(subDirectory, recursive: true); } catch { }
                    }
                }
            }
            catch
            {
            }
        }

        private static readonly TimeSpan ConfirmBatchWindow = TimeSpan.FromMilliseconds(200);

        private readonly System.Threading.Lock confirmLock = new();
        private readonly Dictionary<string, TaskCompletionSource<bool>> pendingConfirms = new(StringComparer.OrdinalIgnoreCase);
        private bool confirmFlushScheduled;

        private bool? DecideWithoutAsking(string filePath)
        {
            if (!File.Exists(filePath)) return false;

            if (sendDecisions.TryGetValue(filePath, out var remembered)) return remembered;

            if (FileSendBlockedReason?.Invoke(filePath) is { } blockedReason)
            {
                Decide(filePath, false);
                ErrorNotifier.NotifyList(Texts.SendFailedTitle, blockedReason, ErrorNotifier.Quote(Path.GetFileName(filePath)));
                return false;
            }

            if (!MultiUserEditSettings.Default.IsExtensionAllowed(filePath))
            {
                Decide(filePath, false);
                ErrorNotifier.NotifyList(
                    Texts.SendFailedTitle,
                    Texts.SendExtensionBlocked,
                    ErrorNotifier.Quote(Path.GetFileName(filePath)),
                    Texts.AllowInSettingsNote);
                return false;
            }

            if (!MultiUserEditSettings.Default.ConfirmBeforeFileSend || MediaFileResolver.IsReceivedCopy(filePath))
            {
                Decide(filePath, true);
                return true;
            }

            return null;
        }

        public bool MayOffer(string filePath) => DecideWithoutAsking(filePath) != false;

        public Task<bool> ConfirmSendAsync(string filePath)
        {
            if (DecideWithoutAsking(filePath) is { } decided) return Task.FromResult(decided);

            lock (confirmLock)
            {
                if (sendDecisions.TryGetValue(filePath, out var remembered)) return Task.FromResult(remembered);
                if (pendingConfirms.TryGetValue(filePath, out var existing)) return existing.Task;

                var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                pendingConfirms[filePath] = waiter;

                if (!confirmFlushScheduled)
                {
                    confirmFlushScheduled = true;
                    _ = Task.Delay(ConfirmBatchWindow).ContinueWith(_ => FlushConfirms(), TaskScheduler.Default);
                }

                return waiter.Task;
            }
        }

        private void FlushConfirms()
        {
            while (true)
            {
                List<KeyValuePair<string, TaskCompletionSource<bool>>> batch;
                lock (confirmLock)
                {
                    batch = [.. pendingConfirms];
                    if (batch.Count == 0)
                    {
                        confirmFlushScheduled = false;
                        return;
                    }
                }

                var confirmed = AskUser([.. batch.Select(entry => Path.GetFileName(entry.Key)).Distinct(StringComparer.OrdinalIgnoreCase)]);

                lock (confirmLock)
                {
                    foreach (var entry in batch)
                    {
                        Decide(entry.Key, confirmed);
                        pendingConfirms.Remove(entry.Key);
                    }
                }

                foreach (var entry in batch) entry.Value.TrySetResult(confirmed);
            }
        }

        private readonly Dictionary<string, Task<bool>> characterQuestions = new(StringComparer.Ordinal);

        public async Task<IReadOnlyList<SharedFile>> ConfirmCharacterSendAsync(string characterName, IReadOnlyList<SharedFile> files)
        {
            var sendable = files
                .Where(file => File.Exists(file.FullPath)
                    && !IsSendDenied(file.FullPath)
                    && FileSendBlockedReason?.Invoke(file.FullPath) == null
                    && MultiUserEditSettings.Default.IsExtensionAllowed(file.FullPath))
                .ToList();
            if (sendable.Count == 0) return [];

            var needsAsk = MultiUserEditSettings.Default.ConfirmBeforeFileSend
                && sendable.Any(file => !IsSendAllowed(file.FullPath) && !MediaFileResolver.IsReceivedCopy(file.FullPath));
            if (needsAsk && !await AskCharacterAsync(characterName, sendable.Count)) return [];

            foreach (var file in sendable) Decide(file.FullPath, true);
            return sendable;
        }

        private Task<bool> AskCharacterAsync(string characterName, int fileCount)
        {
            lock (confirmLock)
            {
                if (characterQuestions.TryGetValue(characterName, out var asked)) return asked;

                var dispatcher = System.Windows.Application.Current?.Dispatcher;
                if (dispatcher == null) return Task.FromResult(false);

                asked = dispatcher.InvokeAsync(() => MessageBoxHelper.Show(
                    string.Format(Texts.CharacterSendConfirm, characterName, fileCount),
                    Texts.SendConfirmTitle,
                    System.Windows.MessageBoxButton.YesNo) == System.Windows.MessageBoxResult.Yes).Task;
                characterQuestions[characterName] = asked;
                return asked;
            }
        }

        private static bool AskUser(IReadOnlyList<string> fileNames)
        {
            if (fileNames.Count == 0) return false;

            const int MaxListed = 15;
            var message = Texts.SendConfirm + "\n\n"
                + string.Join("\n", fileNames.Take(MaxListed).Select(ErrorNotifier.Quote))
                + (fileNames.Count > MaxListed ? "\n" + string.Format(Texts.MoreItems, fileNames.Count - MaxListed) : string.Empty);

            var confirmed = false;
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                confirmed = MessageBoxHelper.Show(
                    message,
                    Texts.SendConfirmTitle,
                    System.Windows.MessageBoxButton.YesNo) == System.Windows.MessageBoxResult.Yes;
            });

            return confirmed;
        }

        private void Decide(string filePath, bool allowed)
        {
            sendDecisions[filePath] = allowed;
            MediaFileResolver.SetOriginalAllowed(filePath, allowed);
        }

        public bool IsSendDenied(string filePath) =>
            sendDecisions.TryGetValue(filePath, out var allowed) && !allowed;

        public bool IsSendAllowed(string filePath) =>
            sendDecisions.TryGetValue(filePath, out var allowed) && allowed;

        public async Task SendFileAsync(string filePath, SessionClient sessionClient, Guid executorId)
        {
            if (!await ConfirmSendAsync(filePath)) return;
            await TransferAsync(filePath, sessionClient, executorId);
        }

        internal Task TransferAsync(string filePath, SessionClient sessionClient, Guid executorId) =>
            TransferAsync(new SharedFile(filePath, Path.GetFileName(filePath)), null, sessionClient, executorId);

        internal Task TransferAsync(SharedFile file, string? characterName, SessionClient sessionClient, Guid executorId) =>
            Task.Run(() => TransferCoreAsync(file, characterName, sessionClient, executorId));

        private async Task TransferCoreAsync(SharedFile file, string? characterName, SessionClient sessionClient, Guid executorId)
        {
            var filePath = file.FullPath;
            var fileName = file.Name;
            if (string.IsNullOrEmpty(fileName)) return;
            if (!File.Exists(filePath)) return;

            if (activeUploads.Values.Any(upload => string.Equals(upload.FilePath, filePath, StringComparison.OrdinalIgnoreCase))) return;
            if (IsAlreadyAnnounced(filePath)) return;
            if (!MayOffer(filePath)) return;
            if (!announcingPaths.TryAdd(filePath, 0)) return;

            MediaFileResolver.SetOriginalAllowed(filePath, true);

            Guid transferId;
            FileAvailableEvent availableEvt;
            IReadOnlyList<Guid> requesters;
            bool hasReplies;

            try
            {
                var hash = await ComputeHashAsync(filePath);
                if (hash == null) return;

                var peerCount = Math.Max(0, GetPeerCount?.Invoke() ?? 0);
                if (peerCount == 0) return;

                transferId = Guid.NewGuid();
                var announcement = new Announcement
                {
                    FilePath = filePath,
                    FileName = fileName,
                    ExpectedReplies = peerCount
                };
                announcements[transferId] = announcement;
                PruneAnnouncements();
                TrackHolders(filePath, hash);

                availableEvt = new FileAvailableEvent(transferId, fileName, new FileInfo(filePath).Length, hash, characterName)
                {
                    DateTime = DateTime.UtcNow,
                    ExecutorId = executorId
                };
                await sessionClient.SendAsync(null, availableEvt);

                (requesters, hasReplies) = await announcement.CollectAsync();
            }
            finally
            {
                announcingPaths.TryRemove(filePath, out _);
                RememberAnnounced(filePath);
            }

            if (requesters.Count == 0)
            {
                if (hasReplies) RecordSent(filePath, wasTransferred: false);
                else await sessionClient.SendAsync(null, availableEvt);
                return;
            }

            if (!await ConfirmSendAsync(filePath)) return;
            await SendChunksAsync(filePath, fileName, transferId, sessionClient, executorId,
                [.. requesters.Select(id => id.ToString())]);
        }

        internal async Task SendDirectAsync(SharedFile file, Guid targetUserId, SessionClient sessionClient, Guid executorId)
        {
            if (string.IsNullOrEmpty(file.Name) || !File.Exists(file.FullPath)) return;

            var size = new FileInfo(file.FullPath).Length;
            if (size >= SmallestAskedSize && GetPeerIds?.Invoke().Contains(targetUserId) == true)
            {
                await OfferToAsync(file, size, targetUserId, sessionClient, executorId);
                return;
            }

            await SendChunksAsync(file.FullPath, file.Name, Guid.NewGuid(),
                sessionClient, executorId, [targetUserId.ToString()]);
        }

        private async Task OfferToAsync(SharedFile file, long size, Guid targetUserId, SessionClient sessionClient, Guid executorId)
        {
            var hash = await ComputeHashAsync(file.FullPath);
            if (hash == null) return;

            var transferId = Guid.NewGuid();
            announcements[transferId] = new Announcement(isClosed: true) { FilePath = file.FullPath, FileName = file.Name, ExpectedReplies = 1 };
            PruneAnnouncements();
            TrackHolders(file.FullPath, hash);

            await sessionClient.SendAsync(targetUserId.ToString(), new FileAvailableEvent(transferId, file.Name, size, hash, null)
            {
                DateTime = DateTime.UtcNow,
                ExecutorId = executorId
            });
        }

        private bool IsAlreadyAnnounced(string filePath)
        {
            var info = new FileInfo(filePath);

            if (announcedFiles.TryGetValue(filePath, out var announced)
                && announced.WriteTime == info.LastWriteTimeUtc
                && announced.Size == info.Length)
            {
                return true;
            }

            var key = SharedFileKey(Path.GetFileName(filePath), info.Length);
            return sharedFileKeys.ContainsKey(key);
        }

        private static string SharedFileKey(string fileName, long size) => $"{fileName}|{size}";

        private readonly ConcurrentDictionary<string, byte> sharedFileKeys = new(StringComparer.OrdinalIgnoreCase);

        private readonly ConcurrentDictionary<string, byte> cancelledTargets = new();

        private static string CancelKey(Guid transferId, Guid userId) => $"{transferId}|{userId}";

        public void NoteCancelledByPeer(Guid transferId, Guid userId) =>
            cancelledTargets.TryAdd(CancelKey(transferId, userId), 0);

        public Guid CancelIncoming(Guid transferId)
        {
            if (!incomingTransfers.TryRemove(transferId, out var transfer)) return Guid.Empty;

            activeDownloads.TryRemove(transferId, out _);
            transfer.Abort();
            NotifySummary();

            return transfer.SenderId;
        }

        internal void NoteSharedFile(string fileName, long size) =>
            sharedFileKeys.TryAdd(SharedFileKey(fileName, size), 0);



        private static readonly ConcurrentDictionary<string, string> fileOwners = new(StringComparer.OrdinalIgnoreCase);

        public static string GetOwnerName(string path) =>
            fileOwners.TryGetValue(path, out var name) ? name : string.Empty;

        private static void RememberOwner(string path, string ownerName)
        {
            if (!string.IsNullOrEmpty(ownerName)) fileOwners[path] = ownerName;
        }

        private void RememberAnnounced(string filePath)
        {
            try
            {
                var info = new FileInfo(filePath);
                announcedFiles[filePath] = (info.LastWriteTimeUtc, info.Length);
                NoteSharedFile(Path.GetFileName(filePath), info.Length);
            }
            catch { }
        }

        public void ForgetAnnouncedFiles()
        {
            announcedFiles.Clear();
            sharedFileKeys.Clear();
        }

        private static void NotifyBlocked(string fileName)
        {
            ErrorNotifier.NotifyList(
                Texts.ReceiveFailedTitle,
                Texts.ReceiveExtensionBlocked,
                ErrorNotifier.Quote(Path.GetFileName(fileName)),
                Texts.AllowInSettingsNote);
        }

        internal async Task HandleFileRequestAsync(FileRequestEvent evt, SessionClient sessionClient, Guid executorId)
        {
            if (!announcements.TryGetValue(evt.TransferId, out var announcement)) return;

            if (evt.HasFile) NoteHolder(announcement.FilePath, evt.ExecutorId);

            if (announcement.TryAddReply(evt.RequesterId, evt.NeedsTransfer)) return;

            if (!evt.NeedsTransfer || !await ConfirmSendAsync(announcement.FilePath)) return;

            await SendChunksAsync(announcement.FilePath, announcement.FileName, evt.TransferId,
                sessionClient, executorId, [evt.RequesterId.ToString()]);
        }

        private static Task SendToTargetsAsync(SessionClient sessionClient, IReadOnlyList<string>? targetIds, object data) =>
            targetIds == null ? sessionClient.SendAsync(null, data) : sessionClient.SendToManyAsync(targetIds, data);

        private IReadOnlyList<Guid>? ResolveRecipients(IReadOnlyList<string>? targetIds)
        {
            if (targetIds == null) return GetPeerIds?.Invoke();

            var resolved = new List<Guid>(targetIds.Count);
            foreach (var id in targetIds)
            {
                if (Guid.TryParse(id, out var parsed) && parsed != Guid.Empty) resolved.Add(parsed);
            }
            return resolved;
        }

        private async Task SendBulkAsync(SessionClient sessionClient, IReadOnlyList<string>? targetIds, object data)
        {
            var recipients = sessionClient.HasFileChannel ? ResolveRecipients(targetIds) : null;
            if (recipients == null || recipients.Count == 0)
            {
                await SendToTargetsAsync(sessionClient, targetIds, data);
                return;
            }

            var overFileChannel = new List<string>();
            var overControlChannel = new List<string>();

            foreach (var recipient in recipients)
            {
                var list = PeerHasFileChannel?.Invoke(recipient) == true ? overFileChannel : overControlChannel;
                list.Add(recipient.ToString());
            }

            if (overFileChannel.Count > 0) await sessionClient.SendFileDataToManyAsync(overFileChannel, data);
            if (overControlChannel.Count > 0) await sessionClient.SendToManyAsync(overControlChannel, data);
        }

        private Task SendChunksAsync(string filePath, string fileName, Guid transferId,
            SessionClient sessionClient, Guid executorId, IReadOnlyList<string>? targetIds) =>
            Task.Run(() => SendChunksCoreAsync(filePath, fileName, transferId, sessionClient, executorId, targetIds));

        private async Task SendChunksCoreAsync(string filePath, string fileName, Guid transferId,
            SessionClient sessionClient, Guid executorId, IReadOnlyList<string>? targetIds)
        {
            if (!File.Exists(filePath)) return;

            var claimed = (ResolveRecipients(targetIds) ?? []).Distinct().Where(id => uploadTargets.TryAdd((filePath, id), 0)).ToList();
            if (targetIds != null)
            {
                if (claimed.Count == 0) return;
                targetIds = [.. claimed.Select(id => id.ToString())];
            }

            var fileInfo = new FileInfo(filePath);
            var fileTask = new FileTask
            {
                FileName = fileName,
                FilePath = filePath,
                TransferId = transferId,
                TotalBytes = fileInfo.Length,
                TransferredBytes = 0
            };

            if (!activeUploads.TryAdd(transferId, fileTask))
            {
                transferId = fileTask.TransferId = Guid.NewGuid();
                activeUploads[transferId] = fileTask;
            }

            NotifySummary();

            try
            {
                var fileSize = fileInfo.Length;
                var chunkSize = ChunkSizeFor(fileSize);
                var totalChunks = (int)Math.Ceiling((double)fileSize / chunkSize);
                var hash = await ComputeHashAsync(filePath);
                acknowledged.GetOrAdd(transferId, _ => new());
                TrackHolders(filePath, hash);
                finalChunks[transferId] = (filePath, totalChunks - 1);

                var recipients = ResolveRecipients(targetIds) ?? [];
                List<Guid> direct = Peers != null && fileSize >= DirectThreshold
                    ? recipients.Where(id => CanUseDirect?.Invoke(id) == true).Distinct().ToList()
                    : [];
                IReadOnlyList<string>? relayTargets = direct.Count == 0
                    ? targetIds
                    : [.. recipients.Except(direct).Select(id => id.ToString())];

                var work = direct
                    .Select(peer => SendToPeerAsync(peer, filePath, fileName, fileSize, transferId, totalChunks, chunkSize, hash, fileTask, sessionClient, executorId))
                    .ToList();
                if (relayTargets == null || relayTargets.Count > 0)
                    work.Add(SendViaRelayAsync(filePath, fileName, fileSize, transferId, totalChunks, chunkSize, hash, relayTargets, 0, true, fileTask, sessionClient, executorId));

                var sent = await Task.WhenAll(work);
                if (sent.Contains(true)) RecordSent(filePath, wasTransferred: true);
            }
            finally
            {
                acknowledged.TryRemove(transferId, out _);
                activeUploads.TryRemove(transferId, out _);
                foreach (var id in claimed) uploadTargets.TryRemove((filePath, id), out _);
                NotifySummary();
            }
        }

        private async Task<bool> SendToPeerAsync(Guid peer, string filePath, string fileName, long fileSize, Guid transferId, int totalChunks,
            int chunkSize, string? hash, FileTask fileTask, SessionClient sessionClient, Guid executorId)
        {
            var start = new PeerTransferStart(transferId, fileName, fileSize, totalChunks, chunkSize, hash, null);
            var (result, next) = await Peers!.SendFileAsync(peer, start, filePath, read =>
            {
                fileTask.TransferredBytes = Math.Min(fileTask.TotalBytes, fileTask.TransferredBytes + read);
                NotifyProgress();
            });

            if (result == PeerSendResult.Completed) NoteHolder(filePath, peer);
            if (result is PeerSendResult.Completed or PeerSendResult.Cancelled) return true;

            return await SendViaRelayAsync(filePath, fileName, fileSize, transferId, totalChunks, chunkSize, hash, [peer.ToString()],
                result == PeerSendResult.NotConnected ? 0 : Math.Clamp(next, 0, totalChunks), result == PeerSendResult.NotConnected, fileTask, sessionClient, executorId);
        }

        private readonly Dictionary<string, Task<bool>> relayQuestions = new(StringComparer.OrdinalIgnoreCase);

        private Task<bool> ConfirmRelayAsync(string filePath, string fileName, long fileSize)
        {
            if (fileSize < RelayLimit) return Task.FromResult(true);

            lock (confirmLock)
            {
                if (relayQuestions.TryGetValue(filePath, out var asked)) return asked;

                var dispatcher = System.Windows.Application.Current?.Dispatcher;
                if (dispatcher == null) return Task.FromResult(false);

                asked = dispatcher.InvokeAsync(() => MessageBoxHelper.Show(
                    string.Format(Texts.LargeFileRelayConfirm, Path.GetFileName(fileName), FormatSize(fileSize)),
                    Texts.SendConfirmTitle,
                    System.Windows.MessageBoxButton.YesNo) == System.Windows.MessageBoxResult.Yes).Task;
                relayQuestions[filePath] = asked;
                return asked;
            }
        }

        private async Task<bool> SendViaRelayAsync(string filePath, string fileName, long fileSize, Guid transferId, int totalChunks, int chunkSize, string? hash,
            IReadOnlyList<string>? targetIds, int firstChunk, bool sendStart, FileTask fileTask, SessionClient sessionClient, Guid executorId)
        {
            if (!await ConfirmRelayAsync(filePath, fileName, fileSize)) return false;

            await relayUploads.WaitAsync();
            try
            {
                await SendViaRelayCoreAsync(filePath, fileName, fileSize, transferId, totalChunks, chunkSize, hash, targetIds, firstChunk, sendStart, fileTask, sessionClient, executorId);
                return true;
            }
            finally
            {
                relayUploads.Release();
            }
        }

        private async Task SendViaRelayCoreAsync(string filePath, string fileName, long fileSize, Guid transferId, int totalChunks, int chunkSize, string? hash,
            IReadOnlyList<string>? targetIds, int firstChunk, bool sendStart, FileTask fileTask, SessionClient sessionClient, Guid executorId)
        {
            if (sendStart)
            {
                var startEvt = new FileTransferStartEvent(transferId, fileName, fileSize, totalChunks, chunkSize, hash)
                {
                    DateTime = DateTime.UtcNow,
                    ExecutorId = executorId
                };
                await SendBulkAsync(sessionClient, targetIds, startEvt);
            }

            var buffer = new byte[chunkSize];
            await using var stream = OpenForSequentialReadAsync(filePath);
            if (firstChunk > 0) stream.Seek((long)firstChunk * chunkSize, SeekOrigin.Begin);

            var targetGuids = targetIds?
                .Select(id => Guid.TryParse(id, out var parsed) ? parsed : Guid.Empty)
                .ToArray();

            var waiters = new List<Guid>(ResolveRecipients(targetIds) ?? []);
            var hadWaiters = waiters.Count > 0;
            var pacer = new TransferPacer(MaxWindow);
            var registered = pacers.GetOrAdd(transferId, _ => new());
            registered[pacer] = 0;

            try
            {
                for (int chunkIndex = firstChunk; chunkIndex < totalChunks; chunkIndex++)
                {
                    if (IsCancelledByEveryone(transferId, targetGuids))
                    {
                        return;
                    }

                    await WaitForAckWindowAsync(transferId, chunkIndex - firstChunk, chunkIndex, waiters, pacer);

                    if (hadWaiters && waiters.Count == 0)
                    {
                        return;
                    }

                    var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false);
                    if (read <= 0) break;

                    var chunkEvt = new FileChunkEvent(transferId, chunkIndex, totalChunks, Convert.ToBase64String(buffer, 0, read))
                    {
                        DateTime = DateTime.UtcNow,
                        ExecutorId = executorId
                    };
                    pacer.Sent(chunkIndex);
                    await SendBulkAsync(sessionClient, targetIds, chunkEvt);

                    fileTask.TransferredBytes = Math.Min(fileTask.TotalBytes, fileTask.TransferredBytes + read);
                    NotifyProgress();
                }
            }
            finally
            {
                registered.TryRemove(pacer, out _);
                if (registered.IsEmpty) pacers.TryRemove(new KeyValuePair<Guid, ConcurrentDictionary<TransferPacer, byte>>(transferId, registered));
            }
        }

        public bool IsCancelledBy(Guid transferId, Guid peer) => cancelledTargets.ContainsKey(CancelKey(transferId, peer));

        public bool AcceptDirectTransfer(Guid sender, PeerTransferStart start, Func<int, bool> ackSink)
        {
            HandleTransferStart(new FileTransferStartEvent(start.TransferId, start.FileName, start.FileSize, start.TotalChunks, start.ChunkSize, start.Hash)
            {
                DateTime = DateTime.UtcNow,
                ExecutorId = sender
            });

            if (!incomingTransfers.TryGetValue(start.TransferId, out var transfer) || transfer.SenderId != sender) return false;
            transfer.AckSink = ackSink;
            return true;
        }

        private async Task WaitForAckWindowAsync(Guid transferId, int sentSoFar, int chunkIndex, List<Guid> waiters, TransferPacer pacer)
        {
            if (waiters.Count == 0) return;

            waiters.RemoveAll(waiter => cancelledTargets.ContainsKey(CancelKey(transferId, waiter)));

            if (IsPeerPresent is { } isPresent)
                waiters.RemoveAll(waiter => !isPresent(waiter));
            else if (GetPeerIds?.Invoke() is { } peers)
                waiters.RemoveAll(waiter => !peers.Contains(waiter));

            if (waiters.Count == 0 || sentSoFar < pacer.Window) return;

            var acked = acknowledged.GetOrAdd(transferId, _ => new());
            var stalledSince = DateTime.UtcNow;
            var previousSlowest = int.MinValue;

            while (waiters.Count > 0)
            {
                var nextAck = pacer.NextAck;
                waiters.RemoveAll(waiter => cancelledTargets.ContainsKey(CancelKey(transferId, waiter)));
                if (waiters.Count == 0) return;

                var slowest = int.MaxValue;
                foreach (var waiter in waiters)
                    slowest = Math.Min(slowest, acked.TryGetValue(waiter, out var value) ? value : -1);

                if (chunkIndex - slowest < pacer.Window) return;

                if (slowest != previousSlowest)
                {
                    previousSlowest = slowest;
                    stalledSince = DateTime.UtcNow;
                }
                else if (DateTime.UtcNow - stalledSince > AckStallTimeout)
                {
                    waiters.RemoveAll(waiter => (acked.TryGetValue(waiter, out var value) ? value : -1) <= slowest);
                    previousSlowest = int.MinValue;
                    continue;
                }

                await Task.WhenAny(nextAck, Task.Delay(AckPollInterval));
            }
        }

        internal void HandleChunkAck(FileChunkAckEvent evt)
        {
            if (finalChunks.TryGetValue(evt.TransferId, out var final) && evt.ChunkIndex == final.Index)
                NoteHolder(final.FilePath, evt.ExecutorId);

            if (!acknowledged.TryGetValue(evt.TransferId, out var acked)) return;

            acked.AddOrUpdate(evt.ExecutorId, evt.ChunkIndex, (_, existing) => Math.Max(existing, evt.ChunkIndex));
            if (pacers.TryGetValue(evt.TransferId, out var registered))
            {
                foreach (var pacer in registered.Keys) pacer.Acked(evt.ExecutorId, evt.ChunkIndex);
            }
        }

        private readonly ConcurrentDictionary<string, SentFileRecord> sentFiles = new(StringComparer.OrdinalIgnoreCase);

        private sealed record FileHolders(string? Hash)
        {
            public ConcurrentDictionary<Guid, byte> Users { get; } = new();
        }

        private readonly ConcurrentDictionary<string, FileHolders> fileHolders = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<Guid, (string FilePath, int Index)> finalChunks = new();

        private void TrackHolders(string filePath, string? hash) =>
            fileHolders.AddOrUpdate(filePath, _ => new FileHolders(hash), (_, known) => known.Hash == hash ? known : new FileHolders(hash));

        private void NoteHolder(string filePath, Guid userId)
        {
            if (fileHolders.TryGetValue(filePath, out var holders) && holders.Users.TryAdd(userId, 0)) SentFilesChanged?.Invoke();
        }

        public bool IsHeldBy(string filePath, Guid userId) =>
            fileHolders.TryGetValue(filePath, out var holders) && holders.Users.ContainsKey(userId);

        public event Action? SentFilesChanged;

        public IReadOnlyList<SentFileRecord> GetSentFiles() => [.. sentFiles.Values.OrderByDescending(record => record.SentAt)];

        private void RecordSent(string filePath, bool wasTransferred)
        {
            try
            {
                var size = File.Exists(filePath) ? new FileInfo(filePath).Length : 0;
                sentFiles.AddOrUpdate(
                    filePath,
                    _ => new SentFileRecord(filePath, size, DateTime.Now, wasTransferred),
                    (_, existing) => new SentFileRecord(filePath, size, DateTime.Now, wasTransferred || existing.WasTransferred));
            }
            catch
            {
                return;
            }

            SentFilesChanged?.Invoke();
        }

        private bool ReuseLocalCopy(Guid transferId, string? localPath, long expectedSize, string? expectedHash = null)
        {
            if (string.IsNullOrEmpty(localPath)) return false;

            try
            {
                var info = new FileInfo(localPath);
                if (!info.Exists || info.Length != expectedSize) return false;
            }
            catch
            {
                return false;
            }

            if (!string.IsNullOrEmpty(expectedHash) && !HasHash(localPath, expectedHash)) return false;

            TransferCompleted?.Invoke(transferId.ToString(), localPath);
            return true;
        }

        internal async Task<(bool NeedsTransfer, bool HasFile)> CheckNeedAsync(FileAvailableEvent evt)
        {
            MediaFileResolver.NoteRemoteFile(evt.FileName, evt.FileSize);

            if (!MultiUserEditSettings.Default.IsExtensionAllowed(evt.FileName))
            {
                NotifyBlocked(evt.FileName);
                return (false, false);
            }

            if (ReceiveBlockedReason?.Invoke(evt.ExecutorId, evt.FileName) is not null)
            {
                return (false, false);
            }

            var characterPath = TachieFileResolver.ResolveLocalPath(
                TachieFileResolver.GetBaseDirectory(evt.CharacterName), evt.FileName);

            foreach (var localPath in new[]
            {
                MediaFileResolver.ResolveLocalOriginal(evt.FileName),
                MediaFileResolver.ResolveLocalTempPath(evt.FileName),
                characterPath
            })
            {
                if (ReuseLocalCopy(evt.TransferId, localPath, evt.FileSize, evt.Hash)) return (false, true);
            }

            return (await ConfirmReceiveAsync(evt), false);
        }

        private readonly ConcurrentDictionary<string, bool> receiveDecisions = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Task<bool>> receiveQuestions = new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim receiveQuestionGate = new(1);

        private Task<bool> ConfirmReceiveAsync(FileAvailableEvent evt)
        {
            if (evt.FileSize < ReceiveThreshold) return Task.FromResult(true);

            var key = SharedFileKey(evt.FileName, evt.FileSize);
            lock (confirmLock)
            {
                if (!receiveQuestions.TryGetValue(key, out var asked))
                {
                    asked = Task.Run(() => AskReceiveInTurnAsync(key, evt));
                    receiveQuestions[key] = asked;
                }

                return asked;
            }
        }

        private async Task<bool> AskReceiveInTurnAsync(string key, FileAvailableEvent evt)
        {
            await receiveQuestionGate.WaitAsync();
            try
            {
                var accepted = AskReceive(evt.FileName, evt.FileSize, GetUserName?.Invoke(evt.ExecutorId) ?? string.Empty);
                receiveDecisions[key] = accepted;
                return accepted;
            }
            finally
            {
                receiveQuestionGate.Release();
            }
        }

        private static bool AskReceive(string fileName, long fileSize, string ownerName)
        {
            var sender = string.IsNullOrEmpty(ownerName) ? Texts.OtherParticipant : string.Format(Texts.Honorific, ownerName);
            var message = string.Format(Texts.LargeFileIncoming, sender, Path.GetFileName(fileName), FormatSize(fileSize));

            var accepted = false;
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                accepted = MessageBoxHelper.Show(
                    message,
                    Texts.LargeFileTitle,
                    System.Windows.MessageBoxButton.YesNo) == System.Windows.MessageBoxResult.Yes;
            });

            return accepted;
        }

        private static string FormatSize(long bytes)
        {
            if (bytes >= 1024L * 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
            if (bytes >= 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0):F1} MB";
            return $"{bytes / 1024.0:F0} KB";
        }

        private async Task<string?> ComputeHashAsync(string filePath)
        {
            try
            {
                if (!File.Exists(filePath)) return null;
                if (CachedHash(filePath) is { } cached) return cached;

                await using var stream = OpenForSequentialReadAsync(filePath);
                var hashBytes = await System.Security.Cryptography.SHA256.HashDataAsync(stream);
                return RememberHash(filePath, Convert.ToHexStringLower(hashBytes));
            }
            catch
            {
                return null;
            }
        }

        private void PruneAnnouncements()
        {
            var expired = announcements
                .Where(pair => DateTime.UtcNow - pair.Value.AnnouncedAt > AnnouncementLifetime)
                .Select(pair => pair.Key)
                .ToList();

            foreach (var transferId in expired) announcements.TryRemove(transferId, out _);
        }

        public void HandleTransferStart(FileTransferStartEvent evt)
        {
            if (!MultiUserEditSettings.Default.IsExtensionAllowed(evt.FileName))
            {
                NotifyBlocked(evt.FileName);
                DeclineTransfer?.Invoke(evt.ExecutorId, evt.TransferId);
                return;
            }

            if (ReceiveBlockedReason?.Invoke(evt.ExecutorId, evt.FileName) is { } refused)
            {
                DeclineTransfer?.Invoke(evt.ExecutorId, evt.TransferId);
                return;
            }

            if (!IsPlausible(evt))
            {
                DeclineTransfer?.Invoke(evt.ExecutorId, evt.TransferId);
                return;
            }

            if (!HasRoomFor(evt.FileSize))
            {
                ErrorNotifier.NotifyList(
                    Texts.DiskFullTitle,
                    Texts.DiskFullLead,
                    ErrorNotifier.Quote(evt.FileName));
                DeclineTransfer?.Invoke(evt.ExecutorId, evt.TransferId);
                return;
            }

            var decided = receiveDecisions.TryGetValue(SharedFileKey(evt.FileName, evt.FileSize), out var accepted);
            if (decided ? !accepted : evt.FileSize >= ReceiveThreshold)
            {
                DeclineTransfer?.Invoke(evt.ExecutorId, evt.TransferId);
                return;
            }

            if (ReuseLocalCopy(evt.TransferId, MediaFileResolver.ResolveLocalOriginal(evt.FileName), evt.FileSize, evt.Hash)
                || ReuseLocalCopy(evt.TransferId, MediaFileResolver.ResolveLocalTempPath(evt.FileName), evt.FileSize, evt.Hash))
            {
                DeclineTransfer?.Invoke(evt.ExecutorId, evt.TransferId);
                return;
            }

            var finalPath = MediaFileResolver.ResolveLocalTempPath(evt.FileName);
            var tempPath = Path.Combine(GetSaveDirectory(), $"{evt.TransferId}.tmp");

            var transfer = new IncomingTransfer(evt.FileName, finalPath, tempPath, evt.TotalChunks, evt.ChunkSize, evt.FileSize, evt.Hash)
            {
                SenderId = evt.ExecutorId
            };
            incomingTransfers[evt.TransferId] = transfer;
            activeDownloads[evt.TransferId] = new FileTask
            {
                FileName = evt.FileName,
                TransferId = evt.TransferId,
                TotalBytes = evt.FileSize,
                TransferredBytes = 0,
                OwnerName = GetUserName?.Invoke(evt.ExecutorId) ?? string.Empty
            };

            NotifySummary();

            if (evt.TotalChunks == 0) FinishTransfer(evt.TransferId, transfer);
        }

        public void HandleChunk(FileChunkEvent evt)
        {
            if (!incomingTransfers.TryGetValue(evt.TransferId, out var transfer)) return;

            if (evt.ExecutorId != transfer.SenderId) return;
            if (evt.TotalChunks != transfer.TotalChunks)
            {
                AbortTransfer(evt.TransferId, transfer);
                return;
            }

            byte[] chunkBytes;
            try
            {
                chunkBytes = Convert.FromBase64String(evt.Data);
            }
            catch
            {
                AbortTransfer(evt.TransferId, transfer);
                return;
            }

            HandleChunkBytes(evt.ExecutorId, evt.TransferId, evt.ChunkIndex, chunkBytes);
        }

        public void HandleChunkBytes(Guid sender, Guid transferId, int chunkIndex, byte[] chunkBytes)
        {
            if (!incomingTransfers.TryGetValue(transferId, out var transfer)) return;
            if (sender != transfer.SenderId) return;

            if (chunkIndex < 0 || chunkIndex >= transfer.TotalChunks)
            {
                AbortTransfer(transferId, transfer);
                return;
            }

            if (DateTime.UtcNow - transfer.LastActivityAt > TransferTimeout)
            {
                AbortTransfer(transferId, transfer);
                return;
            }

            transfer.LastActivityAt = DateTime.UtcNow;

            if (chunkBytes.Length != transfer.ExpectedChunkLength(chunkIndex))
            {
                AbortTransfer(transferId, transfer);
                return;
            }

            if (!transfer.TryMarkReceived(chunkIndex)) return;

            transfer.QueueWrite(() => WriteChunk(transferId, transfer, chunkIndex, chunkBytes));
        }

        private void WriteChunk(Guid transferId, IncomingTransfer transfer, int chunkIndex, byte[] chunkBytes)
        {
            try
            {
                if (!transfer.WriteChunk(chunkIndex, chunkBytes, chunkBytes.Length)) return;
            }
            catch
            {
                AbortTransfer(transferId, transfer);
                return;
            }

            transfer.ReceivedChunks++;

            var isLastChunk = transfer.ReceivedChunks >= transfer.TotalChunks;
            if (transfer.AckSink?.Invoke(chunkIndex) != true)
                SendChunkAck?.Invoke(transfer.SenderId, transferId, chunkIndex);

            if (activeDownloads.TryGetValue(transferId, out var downTask))
            {
                downTask.TransferredBytes = Math.Min(downTask.TotalBytes, downTask.TransferredBytes + chunkBytes.Length);
            }
            NotifyProgress();

            if (!isLastChunk) return;

            FinishTransfer(transferId, transfer);
        }

        private void FinishTransfer(Guid transferId, IncomingTransfer transfer)
        {
            var ownerName = activeDownloads.TryGetValue(transferId, out var task) ? task.OwnerName : string.Empty;

            incomingTransfers.TryRemove(transferId, out _);
            activeDownloads.TryRemove(transferId, out _);

            try
            {
                NotifySummary();
            }
            catch
            {
            }

            try
            {
                transfer.CloseStream();

                if (!File.Exists(transfer.TempPath)) File.WriteAllBytes(transfer.TempPath, []);

                var actualSize = new FileInfo(transfer.TempPath).Length;
                var actualHash = string.IsNullOrEmpty(transfer.ExpectedHash) ? null : HashFile(transfer.TempPath);

                var sizeMatches = transfer.FileSize < 0 || actualSize == transfer.FileSize;
                var hashMatches = string.IsNullOrEmpty(transfer.ExpectedHash)
                    || string.Equals(actualHash, transfer.ExpectedHash, StringComparison.OrdinalIgnoreCase);

                if (!sizeMatches || !hashMatches)
                {
                    try { File.Delete(transfer.TempPath); } catch { }

                    ErrorNotifier.NotifyList(
                        Texts.CorruptedTitle,
                        Texts.CorruptedLead,
                        ErrorNotifier.Quote(transfer.FileName),
                        Texts.ResyncToReceiveNote);
                    return;
                }

                var saveDirectory = Path.GetDirectoryName(transfer.SavePath);
                if (!string.IsNullOrEmpty(saveDirectory)) Directory.CreateDirectory(saveDirectory);

                File.Move(transfer.TempPath, transfer.SavePath, overwrite: true);
                if (KeepsReceivedFiles?.Invoke() == true) receivedFiles.TryRemove(transfer.SavePath, out _);
                else receivedFiles[transfer.SavePath] = 0;
                RememberHash(transfer.SavePath, actualHash);
                NoteSharedFile(Path.GetFileName(transfer.SavePath), new FileInfo(transfer.SavePath).Length);
                RememberOwner(transfer.SavePath, ownerName);

                TransferCompleted?.Invoke(transferId.ToString(), transfer.SavePath);
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not save a received file", ex);
            }
        }

        private void AbortTransfer(Guid transferId, IncomingTransfer transfer)
        {
            incomingTransfers.TryRemove(transferId, out _);
            activeDownloads.TryRemove(transferId, out _);

            transfer.Abort();
            DeclineTransfer?.Invoke(transfer.SenderId, transferId);

            NotifySummary();
        }

        private bool IsCancelledByEveryone(Guid transferId, Guid[]? targetGuids)
        {
            if (targetGuids == null || targetGuids.Length == 0) return false;

            return targetGuids.All(id => cancelledTargets.ContainsKey(CancelKey(transferId, id)));
        }

        private static FileStream OpenForSequentialReadAsync(string filePath) =>
            new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

        private static readonly TimeSpan ProgressNotifyInterval = TimeSpan.FromMilliseconds(200);

        private long lastProgressNotifiedTicks;

        private void NotifyProgress()
        {
            var now = DateTime.UtcNow.Ticks;
            var previous = Interlocked.Read(ref lastProgressNotifiedTicks);

            if (now - previous < ProgressNotifyInterval.Ticks) return;
            if (Interlocked.CompareExchange(ref lastProgressNotifiedTicks, now, previous) != previous) return;

            NotifySummary();
        }

        private void NotifySummary()
        {
            var uploads = activeUploads.ToArray().Select(pair => pair.Value).Where(task => task != null).ToList();
            var downloads = activeDownloads.ToArray().Where(pair => pair.Value != null).ToList();

            if (uploads.Count == 0 && downloads.Count == 0)
            {
                TransferSummaryChanged?.Invoke(new TransferSummary());
                return;
            }

            var allTransfers = uploads.Concat(downloads.Select(pair => pair.Value)).ToList();
            long totalBytes = allTransfers.Sum(t => t.TotalBytes);
            long transferredBytes = allTransfers.Sum(t => t.TransferredBytes);
            double progress = totalBytes > 0 ? (double)transferredBytes / totalBytes * 100.0 : 0.0;

            var rawName = allTransfers.FirstOrDefault()?.FileName ?? string.Empty;
            var currentFile = string.IsNullOrEmpty(rawName) ? string.Empty : Path.GetFileName(rawName.Replace('/', Path.DirectorySeparatorChar));

            var summary = new TransferSummary
            {
                UploadCount = uploads.Count,
                DownloadCount = downloads.Count,
                CurrentFileName = currentFile,
                OverallProgress = Math.Clamp(progress, 0.0, 100.0),
                Items =
                [
                    .. uploads.Select(t => new TransferItemInfo
                    {
                        TransferId = t.TransferId,
                        Name = t.FileName,
                        IsUpload = true,
                        BytesPerSecond = t.BytesPerSecond,
                        OwnerName = t.OwnerName,
                        TotalBytes = t.TotalBytes,
                        TransferredBytes = t.TransferredBytes
                    }),
                    .. downloads.Select(pair => new TransferItemInfo
                    {
                        TransferId = pair.Key,
                        Name = pair.Value.FileName,
                        IsUpload = false,
                        BytesPerSecond = pair.Value.BytesPerSecond,
                        OwnerName = pair.Value.OwnerName,
                        TotalBytes = pair.Value.TotalBytes,
                        TransferredBytes = pair.Value.TransferredBytes
                    })
                ]
            };

            TransferSummaryChanged?.Invoke(summary);
        }

        public bool IsReceivingFile(string fileName) =>
            incomingTransfers.Values.Any(transfer => string.Equals(transfer.FileName, fileName, StringComparison.OrdinalIgnoreCase));

        public bool IsReceivingAny()
        {
            var now = DateTime.UtcNow;
            return incomingTransfers.Values.Any(transfer => now - transfer.LastActivityAt <= TransferTimeout);
        }

        public static void CleanUpIncompleteTransfers()
        {
            try
            {
                var dir = GetSaveDirectory();
                if (!Directory.Exists(dir)) return;

                foreach (var path in Directory.GetFiles(dir, "*.tmp", SearchOption.AllDirectories))
                {
                    try { File.Delete(path); } catch { }
                }

                RemoveEmptyDirectories();
            }
            catch
            {
            }
        }

        public void CancelAll()
        {
            foreach (var transfer in incomingTransfers.Values) transfer.Abort();

            incomingTransfers.Clear();
            activeUploads.Clear();
            uploadTargets.Clear();
            activeDownloads.Clear();
            announcements.Clear();
            announcingPaths.Clear();
            cancelledTargets.Clear();
            acknowledged.Clear();
            finalChunks.Clear();
            fileHolders.Clear();
            NotifySummary();

            CleanUpIncompleteTransfers();
        }
    }
}
