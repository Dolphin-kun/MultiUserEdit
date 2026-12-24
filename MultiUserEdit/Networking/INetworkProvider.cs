using MultiUserEdit.Commons.Events;

namespace MultiUserEdit.Networking
{
    public interface INetworkProvider
    {
        Task ConnectAsync(string url, IReadOnlyDictionary<string, string> headers, bool compress);
        Task DisconnectAsync();
        Task SendAsync(string? targetId, object data);
        Task SendPointerAsync(object data);
        Task SendToManyAsync(IReadOnlyList<string> targetIds, object data);
        void InjectServerMessage(string json);

        event EventHandler<EditEvent> EventReceived;
        event Action Disconnected;
        event Action<string?, string?> RoomNotFound;
        event Action<string?> UpdateAvailable;
        event Action<Guid, bool> PeerDisconnected;
        event Action<string?> RoomInfoReceived;
        event Action<bool, bool> KeptRoomInfoReceived;
        event Action SnapshotRequested;
        event Action ResyncRequired;
        event Action<string, string> KeptRoomNotice;

        bool HasUnacknowledgedEdits { get; }

        string LocalUserId { get; }
        string? RoomId { get; }
    }
}
