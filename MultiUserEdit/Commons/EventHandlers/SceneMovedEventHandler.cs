using MultiUserEdit.Commons.Events;
using MultiUserEdit.ViewModels;

namespace MultiUserEdit.Commons.EventHandlers
{
    internal class SceneMovedEventHandler : IClientEventHandler<SceneMovedEvent>
    {
        public void Handle(SceneMovedEvent editEvent, MultiUserEditViewModel viewModel)
        {
            viewModel.HandleSceneMoved(editEvent);
        }
    }
}
