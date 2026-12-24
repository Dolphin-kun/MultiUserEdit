using System.Text.Encodings.Web;
using System.Text.Json;

namespace MultiUserEdit.Networking
{
    internal static class WireJson
    {
        public static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        public static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    }
}
