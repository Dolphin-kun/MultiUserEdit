namespace MultiUserEdit.Views.Adorners
{
    internal sealed class ChangeObserver<T>(Action onChanged) : IObserver<T>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(T value) => onChanged();
    }
}
