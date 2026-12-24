using MultiUserEdit.Commons.Events;
using MultiUserEdit.Commons.Models;
using MultiUserEdit.Networking;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace MultiUserEdit.Commons
{
    internal sealed class SyncScenesTransfer
    {
        private const int ChunkSize = 256 * 1024;
        private const long MaxTotalBytes = 1024L * 1024 * 1024;
        private const int MaxChunks = 1 << 16;
        private const int BrotliQuality = 5;
        private const int MaxHeldEvents = 20000;
        private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan HoldLifetime = TimeSpan.FromMinutes(3);

        private static ReadOnlySpan<byte> BrotliMark => "MUEB"u8;
        private static int BrotliHeaderSize => BrotliMark.Length + SHA256.HashSizeInBytes;

        private sealed class Pending
        {
            public required byte[]?[] Chunks { get; init; }
            public DateTime StartedAt { get; } = DateTime.UtcNow;
            public int Received { get; set; }
            public long TotalBytes { get; set; }
        }

        private readonly ConcurrentDictionary<Guid, Pending> pending = new();

        private readonly List<EditEvent> held = [];
        private readonly Dictionary<Guid, (OnlineScenes Scenes, Guid ExecutorId, bool IsManual)> completedBeforeBegin = [];
        private const int MaxCompletedBeforeBegin = 4;
        private Guid holdingSyncId;
        private DateTime holdingSince;

        public static IReadOnlyList<SyncScenesChunkEvent> Split(Guid syncId, OnlineScenes scenes, bool isManual, bool useBrotli)
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(scenes, WireJson.Options);
            var payload = useBrotli ? CompressWithBrotli(json) : CompressWithGzip(json);
            var totalChunks = Math.Max(1, (int)Math.Ceiling((double)payload.Length / ChunkSize));

            var chunks = new List<SyncScenesChunkEvent>(totalChunks);
            for (var index = 0; index < totalChunks; index++)
            {
                var offset = index * ChunkSize;
                var length = Math.Min(ChunkSize, payload.Length - offset);

                chunks.Add(new SyncScenesChunkEvent(syncId, index, totalChunks,
                    Convert.ToBase64String(payload, offset, length), isManual));
            }

            return chunks;
        }

        private static byte[] CompressWithGzip(byte[] payload)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal)) gzip.Write(payload);
            return output.ToArray();
        }

        private static byte[] CompressWithBrotli(byte[] payload)
        {
            using var output = new MemoryStream();
            output.Write(new byte[BrotliHeaderSize]);
            using (var brotli = new BrotliStream(output, new BrotliCompressionOptions { Quality = BrotliQuality }, leaveOpen: true)) brotli.Write(payload);

            var result = output.ToArray();
            BrotliMark.CopyTo(result);
            SHA256.HashData(result.AsSpan(BrotliHeaderSize), result.AsSpan(BrotliMark.Length, SHA256.HashSizeInBytes));
            return result;
        }

        private static byte[] Decompress(byte[] payload)
        {
            if (payload.AsSpan().StartsWith(BrotliMark)) return Inflate(OpenBrotli(payload));
            if (payload is [0x1f, 0x8b, ..]) return Inflate(new GZipStream(new MemoryStream(payload), CompressionMode.Decompress));
            return payload;
        }

        private static BrotliStream OpenBrotli(byte[] payload)
        {
            if (payload.Length < BrotliHeaderSize || !SHA256.HashData(payload.AsSpan(BrotliHeaderSize)).AsSpan().SequenceEqual(payload.AsSpan(BrotliMark.Length, SHA256.HashSizeInBytes)))
                throw new InvalidDataException("the synced project is damaged");

            return new BrotliStream(new MemoryStream(payload, BrotliHeaderSize, payload.Length - BrotliHeaderSize), CompressionMode.Decompress);
        }

        private static byte[] Inflate(Stream compressed)
        {
            using var input = compressed;
            using var output = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = input.Read(buffer)) > 0)
            {
                if (output.Length + read > MaxTotalBytes) throw new InvalidDataException("the synced project is too large");
                output.Write(buffer, 0, read);
            }
            return output.ToArray();
        }

        public static bool IsProjectEdit(EditEvent editEvent) => editEvent
            is ItemAddedEvent or ItemRemovedEvent or ItemMovedEvent or ItemUpdatedEvent
            or SceneAddedEvent or SceneRemovedEvent or SceneMovedEvent or SceneRenamedEvent or VideoInfoUpdatedEvent;

        public static bool IsUserActivity(EditEvent editEvent) => editEvent switch
        {
            CursorMovedEvent { IsAutomatic: true } or ItemUpdatedEvent { IsAutomatic: true } => false,
            _ => IsProjectEdit(editEvent) || editEvent is CursorMovedEvent or ItemLockedEvent or ItemUnlockedEvent
        };

        public void BeginHolding(Guid syncId)
        {
            lock (held)
            {
                held.Clear();
                holdingSyncId = syncId;
                holdingSince = DateTime.UtcNow;
            }
        }

        public bool ShouldRelease
        {
            get
            {
                lock (held)
                {
                    if (holdingSyncId == Guid.Empty) return false;

                    return held.Count >= MaxHeldEvents || DateTime.UtcNow - holdingSince > HoldLifetime;
                }
            }
        }

        public bool IsHoldingFor(Guid syncId)
        {
            lock (held) return holdingSyncId == syncId;
        }

        public void KeepUntilBegin(Guid syncId, OnlineScenes scenes, Guid executorId, bool isManual)
        {
            lock (held)
            {
                if (completedBeforeBegin.Count >= MaxCompletedBeforeBegin) completedBeforeBegin.Clear();
                completedBeforeBegin[syncId] = (scenes, executorId, isManual);
            }
        }

        public bool TryTakeCompleted(Guid syncId, out (OnlineScenes Scenes, Guid ExecutorId, bool IsManual) completed)
        {
            lock (held) return completedBeforeBegin.Remove(syncId, out completed);
        }

        public bool IsHolding
        {
            get
            {
                lock (held) return holdingSyncId != Guid.Empty;
            }
        }

        public bool Hold(EditEvent editEvent, bool unlimited)
        {
            if (!IsProjectEdit(editEvent) && editEvent is not SequenceMarkerEvent) return false;

            lock (held)
            {
                if (holdingSyncId == Guid.Empty || (!unlimited && held.Count >= MaxHeldEvents)) return false;

                held.Add(editEvent);
                return true;
            }
        }

        public IReadOnlyList<EditEvent> TakeHeld()
        {
            lock (held)
            {
                holdingSyncId = Guid.Empty;
                if (held.Count == 0) return [];

                var taken = held.ToArray();
                held.Clear();
                return taken;
            }
        }

        public OnlineScenes? Receive(SyncScenesChunkEvent evt)
        {
            DropExpired();

            if (evt.TotalChunks is <= 0 or > MaxChunks || evt.ChunkIndex < 0 || evt.ChunkIndex >= evt.TotalChunks) return null;

            var entry = pending.GetOrAdd(evt.SyncId, _ => new Pending { Chunks = new byte[evt.TotalChunks][] });

            if (entry.Chunks.Length != evt.TotalChunks)
            {
                pending.TryRemove(evt.SyncId, out _);
                return null;
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(evt.Data);
            }
            catch
            {
                pending.TryRemove(evt.SyncId, out _);
                return null;
            }

            lock (entry)
            {
                if (entry.Chunks[evt.ChunkIndex] != null) return null;

                entry.Chunks[evt.ChunkIndex] = bytes;
                entry.Received++;
                entry.TotalBytes += bytes.Length;

                if (entry.TotalBytes > MaxTotalBytes)
                {
                    pending.TryRemove(evt.SyncId, out _);
                    ErrorNotifier.NotifyOnce(
                        Texts.ProjectTooLargeTitle,
                        Texts.ProjectTooLargeMessage);
                    return null;
                }

                if (entry.Received < evt.TotalChunks) return null;
            }

            pending.TryRemove(evt.SyncId, out _);

            try
            {
                var payload = new byte[entry.TotalBytes];
                var offset = 0;
                foreach (var chunk in entry.Chunks)
                {
                    if (chunk == null) return null;

                    chunk.CopyTo(payload, offset);
                    offset += chunk.Length;
                }

                return JsonSerializer.Deserialize<OnlineScenes>(Decompress(payload));
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not assemble the project received while syncing", ex);
                return null;
            }
        }

        public void Clear()
        {
            pending.Clear();

            lock (held)
            {
                held.Clear();
                holdingSyncId = Guid.Empty;
                completedBeforeBegin.Clear();
            }
        }

        private void DropExpired()
        {
            foreach (var pair in pending.ToArray())
            {
                if (pair.Value != null && DateTime.UtcNow - pair.Value.StartedAt > Lifetime)
                    pending.TryRemove(pair.Key, out _);
            }
        }
    }
}
