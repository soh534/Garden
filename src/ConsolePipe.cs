using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;

namespace Garden
{
    // The console through a second door: a named pipe on this computer, open
    // only to the user who runs the engine. A line sent in is a command exactly
    // as if it had been typed, and is shown on the console as it arrives;
    // everything the engine prints goes out to whoever is connected. Nothing
    // can be done through it that the keyboard cannot do.
    //
    // It must never hold the engine up: what a listener has not read yet waits
    // in a queue of its own, and a listener that falls a whole queue behind is
    // let go.
    internal sealed class ConsolePipe : IDisposable
    {
        public const string Name = "garden";
        private const int MaxWaiting = 4096;      // pieces of output one listener may have unread

        private sealed class Listener
        {
            public required NamedPipeServerStream Pipe;
            public readonly BlockingCollection<string> Waiting = new(MaxWaiting);
        }

        private readonly string _name;
        private readonly Action<string> _command;
        private readonly CancellationTokenSource _cts = new();
        private readonly object _lock = new();
        private readonly List<Listener> _listeners = new();
        private NamedPipeServerStream? _open;      // the instance waiting for the next listener
        private TextWriter? _console;              // the console as it was before Open

        // `command` is given each whole line a listener sends
        public ConsolePipe(string name, Action<string> command)
        {
            _name = name;
            _command = command;
        }

        // False, with a line saying why, when the name cannot be had: the
        // engine then takes commands from the keyboard only.
        public bool Open()
        {
            NamedPipeServerStream first;
            try
            {
                first = Make(PipeOptions.FirstPipeInstance);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"[console pipe] '{_name}' cannot be opened: {ex.Message.Trim()} Is another engine running? Commands come from the keyboard only.");
                return false;
            }
            _console = Console.Out;
            Console.SetOut(new Tee(_console, Say));
            Task.Run(() => Accept(first));
            return true;
        }

        private NamedPipeServerStream Make(PipeOptions also)
        {
            return new NamedPipeServerStream(_name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | also);
        }

        private async Task Accept(NamedPipeServerStream pipe)
        {
            try
            {
                while (true)
                {
                    lock (_lock) { _open = pipe; }
                    await pipe.WaitForConnectionAsync(_cts.Token);
                    var listener = new Listener { Pipe = pipe };
                    lock (_lock) { _listeners.Add(listener); }
                    _ = Task.Run(() => Send(listener));
                    _ = Task.Run(() => Receive(listener));
                    pipe = Make(PipeOptions.None);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _console?.WriteLine($"[console pipe] closed to new listeners: {ex.Message}");
            }
        }

        // Only whole lines are commands: what a listener sends without ending
        // the line is never run.
        private async Task Receive(Listener listener)
        {
            var bytes = new byte[4096];
            var decoder = Encoding.UTF8.GetDecoder();
            var chars = new char[4096];
            var line = new StringBuilder();
            try
            {
                while (true)
                {
                    int read = await listener.Pipe.ReadAsync(bytes, _cts.Token);
                    if (read == 0)
                    {
                        break;
                    }
                    int count = decoder.GetChars(bytes, 0, read, chars, 0);
                    for (int i = 0; i < count; i++)
                    {
                        if (chars[i] != '\n')
                        {
                            line.Append(chars[i]);
                            continue;
                        }
                        string command = line.ToString().TrimEnd('\r');
                        line.Clear();
                        if (command.Trim().Length > 0)
                        {
                            Console.WriteLine($"> {command}");
                            _command(command);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            LetGo(listener);
        }

        private void Send(Listener listener)
        {
            try
            {
                foreach (string text in listener.Waiting.GetConsumingEnumerable(_cts.Token))
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(text);
                    listener.Pipe.Write(bytes, 0, bytes.Length);
                    listener.Pipe.Flush();
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            LetGo(listener);
        }

        // everything printed, to every listener; never waits for one
        private void Say(string text)
        {
            List<Listener>? behind = null;
            lock (_lock)
            {
                foreach (Listener listener in _listeners)
                {
                    bool queued = false;
                    try { queued = listener.Waiting.TryAdd(text); }
                    catch (InvalidOperationException) { }      // already let go
                    if (!queued)
                    {
                        (behind ??= new()).Add(listener);
                    }
                }
            }
            if (behind != null)
            {
                foreach (Listener listener in behind)
                {
                    LetGo(listener);
                }
            }
        }

        private void LetGo(Listener listener)
        {
            lock (_lock)
            {
                if (!_listeners.Remove(listener))
                {
                    return;
                }
            }
            listener.Waiting.CompleteAdding();
            try { listener.Pipe.Dispose(); } catch (IOException) { }
        }

        public void Dispose()
        {
            _cts.Cancel();
            if (_console != null)
            {
                Console.SetOut(_console);
            }
            List<Listener> all;
            NamedPipeServerStream? open;
            lock (_lock)
            {
                all = _listeners.ToList();
                open = _open;
            }
            foreach (Listener listener in all)
            {
                LetGo(listener);
            }
            try { open?.Dispose(); } catch (IOException) { }
        }

        private sealed class Tee : TextWriter
        {
            private readonly TextWriter _console;
            private readonly Action<string> _also;

            public Tee(TextWriter console, Action<string> also)
            {
                _console = console;
                _also = also;
            }

            public override Encoding Encoding => _console.Encoding;

            public override void Write(char value)
            {
                _console.Write(value);
                _also(value.ToString());
            }

            public override void Write(string? value)
            {
                if (value == null)
                {
                    return;
                }
                _console.Write(value);
                _also(value);
            }

            public override void Write(char[] buffer, int index, int count)
            {
                _console.Write(buffer, index, count);
                _also(new string(buffer, index, count));
            }

            public override void Flush() => _console.Flush();
        }
    }
}
