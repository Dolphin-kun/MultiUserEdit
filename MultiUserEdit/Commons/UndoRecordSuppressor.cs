using System.Runtime.CompilerServices;
using YukkuriMovieMaker.UndoRedo;

namespace MultiUserEdit.Commons
{
    internal static class UndoRecordSuppressor
    {
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "isUndoRedoing")]
        private static extern ref bool IsUndoRedoing(UndoRedoManager manager);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "subscribingItems")]
        private static extern ref List<IUndoRedoable> SubscribingItems(UndoRedoManager manager);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "UndoRedoCommandCreated")]
        private static extern ref EventHandler? CommandCreated(UndoRedoManager manager);

        public sealed class Scope : IDisposable
        {
            private readonly UndoRedoManager? manager;
            private readonly IUndoRedoable[] sources = [];
            private readonly bool wasUndoRedoing;
            private object? changedBy;

            internal Scope(UndoRedoManager? manager, bool notify)
            {
                if (manager == null) return;

                try
                {
                    ref var undoRedoing = ref IsUndoRedoing(manager);
                    wasUndoRedoing = undoRedoing;
                    undoRedoing = true;
                    this.manager = manager;
                    if (!notify) return;

                    var items = SubscribingItems(manager);
                    lock (items) sources = [.. items];
                    foreach (var source in sources) source.UndoRedoCommandCreated += OnCommandCreated;
                }
                catch (MissingMemberException)
                {
                }
            }

            private void OnCommandCreated(object? sender, UndoRedoEventArgs e) => changedBy ??= sender ?? manager;

            public void Dispose()
            {
                if (manager == null) return;

                foreach (var source in sources) source.UndoRedoCommandCreated -= OnCommandCreated;
                IsUndoRedoing(manager) = wasUndoRedoing;
                if (changedBy != null) CommandCreated(manager)?.Invoke(changedBy, EventArgs.Empty);
            }
        }

        public static Scope Suppress(UndoRedoManager? manager, bool notify = true) => new(manager, notify);
    }
}
