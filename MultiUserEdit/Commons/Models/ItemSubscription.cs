using System.ComponentModel;
using YukkuriMovieMaker.UndoRedo;

namespace MultiUserEdit.Commons.Models
{
    public sealed class ItemSubscription(PropertyChangedEventHandler propertyChangedHandler, EventHandler<UndoRedoEventArgs> commandCreatedHandler)
    {
        public PropertyChangedEventHandler PropertyChangedHandler { get; } = propertyChangedHandler;
        public EventHandler<UndoRedoEventArgs> CommandCreatedHandler { get; } = commandCreatedHandler;
    }
}
