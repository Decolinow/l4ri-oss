using System.Collections.Immutable;
using System.Text;

namespace Lari.AI.Api.Tests;

/// <summary>
/// Lets a test read what the host it starts writes to the console (the Serilog console sink writes there) without taking the
/// console away from other tests. A tee writer is installed once for the process and is never replaced or restored: every
/// write still reaches the original console, and every capture that is open at that moment gets a copy. A test therefore
/// cannot lose lines of another test or leave a redirection behind, and a capture sees at least everything its own test
/// wrote. It may also hold lines that a concurrently running test wrote, so a test asserts on content only its own host
/// produces (the TestServer does not keep the caller's async context, so the lines cannot be attributed to a flow).
/// </summary>
internal static class ConsoleTee
{
    private static readonly object InstallLock = new();
    private static ImmutableList<Capture> _captures = [];
    private static bool _installed;

    /// <summary>Starts a capture. Dispose the result to end it.</summary>
    public static Capture Begin()
    {
        Install();
        var capture = new Capture();
        ImmutableInterlocked.Update(ref _captures, list => list.Add(capture));
        return capture;
    }

    private static void Install()
    {
        lock (InstallLock)
        {
            if (_installed)
            {
                return;
            }

            Console.SetOut(new TeeWriter(Console.Out));
            _installed = true;
        }
    }

    internal sealed class Capture : IDisposable
    {
        private readonly StringBuilder _text = new();

        public string Text
        {
            get
            {
                lock (_text)
                {
                    return _text.ToString();
                }
            }
        }

        internal void Append(ReadOnlySpan<char> value)
        {
            lock (_text)
            {
                _text.Append(value);
            }
        }

        public void Dispose() => ImmutableInterlocked.Update(ref _captures, list => list.Remove(this));
    }

    private sealed class TeeWriter(TextWriter original) : TextWriter
    {
        public override Encoding Encoding => original.Encoding;

        public override void Write(char value)
        {
            original.Write(value);
            Copy(new ReadOnlySpan<char>(in value));
        }

        public override void Write(char[] buffer, int index, int count)
        {
            original.Write(buffer, index, count);
            Copy(buffer.AsSpan(index, count));
        }

        public override void Write(string? value)
        {
            original.Write(value);
            Copy(value);
        }

        public override void Write(ReadOnlySpan<char> buffer)
        {
            original.Write(buffer);
            Copy(buffer);
        }

        public override void Flush() => original.Flush();

        private static void Copy(ReadOnlySpan<char> value)
        {
            foreach (var capture in _captures)
            {
                capture.Append(value);
            }
        }
    }
}
