using System.Windows.Media;

namespace MultiUserEdit.Commons.Models
{
    public sealed record FileRecipient(string UserName, Color ThemeColor, bool HasFile)
    {
        public Color FillColor => HasFile ? ThemeColor : Colors.Transparent;

        public string StatusText => HasFile ? Texts.RecipientReceived : Texts.RecipientWaiting;
    }
}
