using System.Text.Encodings.Web;
using System.Text.Json;

namespace Lari.AI.Observability.Logging.Sinks.Loki;

internal static class LokiJson
{
    // Relaxed escaping keeps quotes and non-ASCII text readable and the payload small;
    // the output is still strictly valid JSON.
    internal static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
