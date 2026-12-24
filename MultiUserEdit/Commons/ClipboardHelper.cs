using System.Runtime.InteropServices;
using System.Windows;

namespace MultiUserEdit.Commons
{
    internal static class ClipboardHelper
    {
        public static bool TrySetText(string text)
        {
            try
            {
                Clipboard.SetDataObject(text, true);
                return true;
            }
            catch (ExternalException)
            {
                return false;
            }
        }

        public static string? TryGetText()
        {
            try
            {
                return Clipboard.ContainsText() ? Clipboard.GetText() : null;
            }
            catch (ExternalException)
            {
                return null;
            }
        }
    }
}
