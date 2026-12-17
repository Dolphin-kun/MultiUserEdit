using MultiUserEdit.Commons.Events;
using MultiUserEdit.Commons.Models;
using Newtonsoft.Json.Linq;
using YukkuriMovieMaker.Project.Items;

namespace MultiUserEdit.Commons
{
    public partial class CollaborationSession
    {
        private static readonly JsonMergeSettings WebMergeSettings = new()
        {
            MergeArrayHandling = MergeArrayHandling.Replace,
            MergeNullValueHandling = MergeNullValueHandling.Merge,
        };

        private bool IsWebEchoResponder()
        {
            if (IsSpectator) return false;
            var smallest = Participants
                .Where(p => !p.IsWeb && p.Status != UserStatus.Disconnected)
                .Select(p => p.UserId)
                .Append(LocalUserId)
                .Min();
            return smallest == LocalUserId;
        }

        private string? CaptureWebExpectation(EditEvent editEvent)
        {
            if (editEvent.ExecutorId == LocalUserId || !webParticipants.ContainsKey(editEvent.ExecutorId)) return null;

            switch (editEvent)
            {
                case ItemAddedEvent added:
                    return IsWebEchoResponder() ? added.ItemJson : null;
                case ItemUpdatedEvent updated:
                    if (!IsWebEchoResponder()) return null;
                    var item = FindItem(updated.TimelineIndex, updated.ItemId);
                    if (item == null || item is UnloadableItem) return null;
                    try
                    {
                        var expected = JObject.Parse(eventSender.SerializeForBaseline(item));
                        expected.Merge(JObject.Parse(updated.ItemJson), WebMergeSettings);
                        return expected.ToString(Newtonsoft.Json.Formatting.None);
                    }
                    catch
                    {
                        return null;
                    }
                default:
                    return null;
            }
        }

        private void EchoWebResult(EditEvent editEvent, string expected)
        {
            var (itemId, timelineIndex) = editEvent switch
            {
                ItemAddedEvent added => (added.ItemId, added.TimelineIndex),
                ItemUpdatedEvent updated => (updated.ItemId, updated.TimelineIndex),
                _ => (Guid.Empty, -1),
            };
            var item = FindItem(timelineIndex, itemId);
            if (item == null || item is UnloadableItem) return;

            eventSender.SetBaseline(itemId, expected);
            _ = eventSender.SendItemUpdatedAsync(item, timelineIndex, isAutomatic: true);
        }
    }
}
