using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RomExtractor.Services;

/// <summary>Runs redirected command-line tools and owns their output and cancellation cleanup.</summary>
internal static class ProcessRunner
{
    public static ProcessStartInfo CreateStartInfo(
        string executable, IReadOnlyList<string> arguments, string? workingDirectory = null, Encoding? encoding = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (workingDirectory is not null) startInfo.WorkingDirectory = workingDirectory;
        if (encoding is not null)
        {
            startInfo.StandardOutputEncoding = encoding;
            startInfo.StandardErrorEncoding = encoding;
        }
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        var toolName = Path.GetFileNameWithoutExtension(executable);
        if (toolName.Equals("adb", StringComparison.OrdinalIgnoreCase) ||
            toolName.Equals("fastboot", StringComparison.OrdinalIgnoreCase))
            ConfigurePlatformToolsEnvironment(startInfo);
        return startInfo;
    }

    // MeowArch localizes status lines; our parsers require stable, uncolored English output.
    // These settings also reach adb/fastboot children launched by scrcpy or a flash script.
    public static void ConfigurePlatformToolsEnvironment(ProcessStartInfo startInfo)
    {
        startInfo.Environment["LANG"] = "C";
        startInfo.Environment["LC_ALL"] = "C";
        startInfo.Environment["LANGUAGE"] = "en";
        startInfo.Environment["NO_COLOR"] = "1";
    }

    public static async Task<int> RunAsync(
        ProcessStartInfo startInfo, Action<string>? standardOutput = null, Action<string>? standardError = null,
        CancellationToken cancellationToken = default)
    {
        if (startInfo.UseShellExecute || !startInfo.RedirectStandardOutput || !startInfo.RedirectStandardError)
            throw new ArgumentException(
                "The process must redirect both output streams without shell execution.", nameof(startInfo));
        cancellationToken.ThrowIfCancellationRequested();

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start()) throw new InvalidOperationException($"Unable to start {startInfo.FileName}.");

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Exception? outputFailure = null;
        var outputTask = Task.CompletedTask;
        var errorTask = Task.CompletedTask;
        try
        {
            // Scripts that contain pause/read must see EOF rather than wait for interactive input.
            if (startInfo.RedirectStandardInput)
            {
                try { process.StandardInput.Close(); } catch { }
            }
            outputTask = Task.Run(() => PumpAsync(process.StandardOutput, standardOutput));
            errorTask = Task.Run(() => PumpAsync(process.StandardError, standardError));
            await process.WaitForExitAsync(stop.Token).ConfigureAwait(false);
            await Task.WhenAll(outputTask, errorTask).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            stop.Cancel();
            // Await exit before callers remove a working directory that the tool may still hold.
            using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await process.WaitForExitAsync(cleanupTimeout.Token).ConfigureAwait(false); } catch { }
            try { await Task.WhenAll(outputTask, errorTask).ConfigureAwait(false); } catch { }
            cancellationToken.ThrowIfCancellationRequested();
            if (outputFailure is not null) ExceptionDispatchInfo.Capture(outputFailure).Throw();
            throw;
        }

        async Task PumpAsync(StreamReader reader, Action<string>? receive)
        {
            try
            {
                string? line;
                while ((line = await reader.ReadLineAsync(stop.Token).ConfigureAwait(false)) is not null)
                    receive?.Invoke(line);
            }
            catch (Exception ex) when (!stop.IsCancellationRequested)
            {
                Interlocked.CompareExchange(ref outputFailure, ex, null);
                // A failed consumer must not leave the process blocked on an undrained pipe.
                stop.Cancel();
                throw;
            }
        }
    }

    /// <summary>MeowArch only emits byte progress to a console. Use a hidden ConPTY,
    /// keeping the supplied binary intact; stdout/stderr share the console stream.</summary>
    public static async Task<int> RunWithConsoleAsync(ProcessStartInfo startInfo,
        Action<string> receive, CancellationToken cancellationToken = default)
    {
        if (startInfo.UseShellExecute || !startInfo.RedirectStandardOutput || !startInfo.RedirectStandardError)
            throw new ArgumentException("The process must redirect both output streams without shell execution.", nameof(startInfo));
        ArgumentNullException.ThrowIfNull(receive);
        cancellationToken.ThrowIfCancellationRequested();
        var pipeReceiveLock = new object();
        void ReceiveFromPipe(string line) { lock (pipeReceiveLock) receive(line); }
        if (!OperatingSystem.IsWindows())
            return await RunAsync(startInfo, ReceiveFromPipe, ReceiveFromPipe, cancellationToken).ConfigureAwait(false);

        IntPtr inputRead = IntPtr.Zero, inputWrite = IntPtr.Zero;
        IntPtr outputRead = IntPtr.Zero, outputWrite = IntPtr.Zero, console = IntPtr.Zero;
        IntPtr attributes = IntPtr.Zero, environment = IntPtr.Zero;
        var information = new ConsoleNative.ProcessInformation();
        Task outputTask = Task.CompletedTask;
        FileStream? outputStream = null;
        Exception? receiveFailure = null;
        var attributesInitialized = false;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            if (!ConsoleNative.CreatePipe(out inputRead, out inputWrite, IntPtr.Zero, 0) ||
                !ConsoleNative.CreatePipe(out outputRead, out outputWrite, IntPtr.Zero, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            int result;
            try
            {
                result = ConsoleNative.CreatePseudoConsole(new ConsoleNative.Coord { X = 200, Y = 30 },
                    inputRead, outputWrite, 0, out console);
            }
            catch (EntryPointNotFoundException) { result = -1; }
            if (result < 0)
            {
                // This fallback is before process creation: a write command is never retried.
                receive("[进度] 当前系统未提供控制台进度，回落到阶段信息。");
                return await RunAsync(startInfo, ReceiveFromPipe, ReceiveFromPipe, cancellationToken).ConfigureAwait(false);
            }
            Close(ref inputRead);
            Close(ref outputWrite);
            outputStream = new FileStream(new SafeFileHandle(outputRead, true), FileAccess.Read);
            outputRead = IntPtr.Zero;

            IntPtr size = IntPtr.Zero;
            ConsoleNative.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            attributes = Marshal.AllocHGlobal(size);
            if (!ConsoleNative.InitializeProcThreadAttributeList(attributes, 1, 0, ref size))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            attributesInitialized = true;
            if (!ConsoleNative.UpdateProcThreadAttribute(attributes, 0, (IntPtr)0x00020016,
                    console, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var startup = new ConsoleNative.StartupInfoEx
            {
                StartupInfo = new ConsoleNative.StartupInfo
                {
                    Size = Marshal.SizeOf<ConsoleNative.StartupInfoEx>(),
                    Flags = 0x00000100 // NULL standard handles select ConPTY instead of the parent's redirected pipes.
                },
                AttributeList = attributes
            };
            var command = new StringBuilder(QuoteWindowsArgument(startInfo.FileName));
            if (startInfo.ArgumentList.Count > 0)
                foreach (var argument in startInfo.ArgumentList) command.Append(' ').Append(QuoteWindowsArgument(argument));
            else if (!string.IsNullOrEmpty(startInfo.Arguments)) command.Append(' ').Append(startInfo.Arguments);
            // ConPTY is a terminal even when this GUI was launched from a TERM=dumb host.
            startInfo.Environment["TERM"] = "xterm-256color";
            var variables = startInfo.Environment.Where(pair => pair.Value is not null)
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => pair.Key + "=" + pair.Value);
            environment = Marshal.StringToHGlobalUni(string.Join('\0', variables) + "\0\0");
            cancellationToken.ThrowIfCancellationRequested();
            if (!ConsoleNative.CreateProcess(null, command, IntPtr.Zero, IntPtr.Zero, false,
                    0x00080000 | 0x00000400, environment,
                    string.IsNullOrEmpty(startInfo.WorkingDirectory) ? null : startInfo.WorkingDirectory,
                    ref startup, out information))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            Close(ref information.Thread);
            // Drain before waiting/closing ConPTY; ClosePseudoConsole waits for its output consumer.
            outputTask = PumpConsoleAsync(outputStream);
            // Keep the input channel alive: closing it terminates the pseudoconsole session.
            // Noninteractive cmd scripts redirect their own stdin from NUL.
            uint waitResult;
            while ((waitResult = ConsoleNative.WaitForSingleObject(information.Process, 0)) == 0x102)
                await Task.Delay(20, stop.Token).ConfigureAwait(false);
            if (waitResult != 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!ConsoleNative.GetExitCodeProcess(information.Process, out var exitCode))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var closingConsole = console;
            console = IntPtr.Zero;
            await Task.Run(() => ConsoleNative.ClosePseudoConsole(closingConsole)).ConfigureAwait(false);
            await outputTask.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (receiveFailure is not null) ExceptionDispatchInfo.Capture(receiveFailure).Throw();
            return unchecked((int)exitCode);
        }
        catch
        {
            if (information.Process != IntPtr.Zero && ConsoleNative.WaitForSingleObject(information.Process, 0) == 0x102)
            {
                try
                {
                    using var process = Process.GetProcessById(unchecked((int)information.Id));
                    process.Kill(entireProcessTree: true);
                }
                catch { ConsoleNative.TerminateProcess(information.Process, 1); }
                await Task.Run(() => ConsoleNative.WaitForSingleObject(information.Process, 5000)).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (receiveFailure is not null) ExceptionDispatchInfo.Capture(receiveFailure).Throw();
            throw;
        }
        finally
        {
            Close(ref inputRead);
            Close(ref inputWrite);
            Close(ref outputWrite);
            Close(ref outputRead);
            if (console != IntPtr.Zero)
            {
                // If setup failed before a reader was started there is no child/output to drain.
                ConsoleNative.ClosePseudoConsole(console);
            }
            try { await outputTask.ConfigureAwait(false); } catch { }
            outputStream?.Dispose();
            Close(ref information.Thread);
            Close(ref information.Process);
            if (attributes != IntPtr.Zero)
            {
                if (attributesInitialized) ConsoleNative.DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(attributes);
            }
            if (environment != IntPtr.Zero) Marshal.FreeHGlobal(environment);
        }

        async Task PumpConsoleAsync(Stream stream)
        {
            using var reader = new StreamReader(stream, new UTF8Encoding(false, false), false, 4096, leaveOpen: true);
            var decoder = new ConsoleOutputDecoder(line =>
            {
                if (receiveFailure is not null) return; // keep draining after a failed consumer
                try { receive(line); }
                catch (Exception ex)
                {
                    receiveFailure = ex;
                    stop.Cancel();
                }
            });
            try
            {
                var buffer = new char[4096];
                int count;
                while ((count = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
                    decoder.Feed(buffer.AsSpan(0, count));
            }
            catch (IOException) { /* Closing a Windows pseudoconsole breaks its output pipe. */ }
            finally { decoder.Flush(); }
        }
        static void Close(ref IntPtr handle)
        {
            if (handle != IntPtr.Zero && handle != (IntPtr)(-1)) ConsoleNative.CloseHandle(handle);
            handle = IntPtr.Zero;
        }
    }

    // ConPTY can encode a carriage-return redraw as cursor positioning, not a newline.
    // Retain screen rows so optimized partial redraws still produce complete progress frames.
    internal sealed class ConsoleOutputDecoder(Action<string> receive)
    {
        private readonly StringBuilder[] _rows = Enumerable.Range(0, 30).Select(_ => new StringBuilder()).ToArray();
        private readonly StringBuilder _control = new();
        private int _row, _column, _state; // text / ESC / CSI / OSC / OSC-ESC
        private bool _dirty;

        public void Feed(ReadOnlySpan<char> text)
        {
            foreach (var ch in text)
            {
                if (_state == 3) { if (ch == '\a') _state = 0; else if (ch == '\u001b') _state = 4; continue; }
                if (_state == 4) { _state = ch == '\\' || ch == '\a' ? 0 : 3; continue; }
                if (_state == 1)
                {
                    _state = ch == '[' ? 2 : ch == ']' ? 3 : 0;
                    _control.Clear();
                    continue;
                }
                if (_state == 2)
                {
                    if (ch is >= '@' and <= '~') { Control(ch); _state = 0; }
                    else if (_control.Length < 256) _control.Append(ch);
                    else _state = 0;
                    continue;
                }
                switch (ch)
                {
                    case '\u001b': _state = 1; break;
                    case '\r': Flush(); _column = 0; break;
                    case '\n':
                        Flush();
                        _column = 0;
                        if (_row < _rows.Length - 1) _row++;
                        else
                        {
                            for (var i = 1; i < _rows.Length; i++) _rows[i - 1] = _rows[i];
                            _rows[^1] = new StringBuilder();
                        }
                        break;
                    case '\b': _column = Math.Max(0, _column - 1); break;
                    case '\t': _column = Math.Min(16383, (_column / 8 + 1) * 8); break;
                    default:
                        if (ch < ' ' || _column >= 16384) break;
                        var line = _rows[_row];
                        if (line.Length <= _column) line.Append(' ', _column - line.Length + 1);
                        if (line[_column] != ch) { line[_column] = ch; _dirty = true; }
                        _column++;
                        break;
                }
            }
        }

        public void Flush()
        {
            if (!_dirty) return;
            var text = _rows[_row].ToString().TrimEnd();
            _dirty = false;
            if (text.Length > 0) receive(text);
        }

        private void Control(char command)
        {
            var value = _control.ToString();
            if (value.StartsWith('?') || value.StartsWith('>')) return; // terminal modes
            var parameters = value.Split(';');
            int Number(int index, int fallback = 1) => index < parameters.Length &&
                int.TryParse(parameters[index], out var n) ? Math.Clamp(n, 0, 16384) : fallback;
            void Move(int row, int column)
            {
                row = Math.Clamp(row, 0, _rows.Length - 1);
                column = Math.Clamp(column, 0, 16383);
                if (row != _row || column < _column) Flush();
                _row = row; _column = column;
            }
            var line = _rows[_row];
            switch (command)
            {
                case 'H': case 'f': Move(Math.Max(1, Number(0)) - 1, Math.Max(1, Number(1)) - 1); break;
                case 'G': Move(_row, Math.Max(1, Number(0)) - 1); break;
                case 'A': Move(_row - Math.Max(1, Number(0)), _column); break;
                case 'B': Move(_row + Math.Max(1, Number(0)), _column); break;
                case 'C': Move(_row, _column + Math.Max(1, Number(0))); break;
                case 'D': Move(_row, _column - Math.Max(1, Number(0))); break;
                case 'X':
                    for (var i = _column; i < Math.Min(line.Length, _column + Math.Max(1, Number(0))); i++)
                        if (line[i] != ' ') { line[i] = ' '; _dirty = true; }
                    break;
                case 'K':
                    var mode = Number(0, 0);
                    if (mode == 0 && _column < line.Length) { line.Length = _column; _dirty = true; }
                    else if (mode == 2) { line.Clear(); _dirty = true; }
                    else if (mode == 1)
                        for (var i = 0; i <= _column && i < line.Length; i++) line[i] = ' ';
                    Flush(); // MeowArch ends its progress redraw with clear-to-EOL.
                    break;
                case 'J':
                    Flush();
                    if (Number(0, 0) is 2 or 3) foreach (var row in _rows) row.Clear();
                    break;
            }
        }
    }

    private static string QuoteWindowsArgument(string argument)
    {
        var quoted = new StringBuilder("\"");
        var slashes = 0;
        foreach (var character in argument)
        {
            if (character == '\\') { slashes++; continue; }
            if (character == '"') quoted.Append('\\', slashes * 2 + 1).Append(character);
            else quoted.Append('\\', slashes).Append(character);
            slashes = 0;
        }
        return quoted.Append('\\', slashes * 2).Append('"').ToString();
    }

    private static class ConsoleNative
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct Coord { internal short X, Y; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct StartupInfo
        {
            internal int Size;
            internal IntPtr Reserved, Desktop, Title;
            internal int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
            internal short ShowWindow, ReservedSize;
            internal IntPtr ReservedData, Input, Output, Error;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct StartupInfoEx { internal StartupInfo StartupInfo; internal IntPtr AttributeList; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct ProcessInformation { internal IntPtr Process, Thread; internal uint Id, ThreadId; }
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CreatePipe(out IntPtr read, out IntPtr write, IntPtr security, uint size);
        [DllImport("kernel32.dll")]
        internal static extern int CreatePseudoConsole(Coord size, IntPtr input, IntPtr output, uint flags, out IntPtr console);
        [DllImport("kernel32.dll")]
        internal static extern void ClosePseudoConsole(IntPtr console);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value,
            IntPtr size, IntPtr previous, IntPtr returnedSize);
        [DllImport("kernel32.dll")]
        internal static extern void DeleteProcThreadAttributeList(IntPtr list);
        [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CreateProcess(string? application, StringBuilder command, IntPtr processSecurity,
            IntPtr threadSecurity, bool inherit, uint flags, IntPtr environment, string? directory,
            ref StartupInfoEx startup, out ProcessInformation information);
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetExitCodeProcess(IntPtr process, out uint code);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool TerminateProcess(IntPtr process, uint code);
        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CloseHandle(IntPtr handle);
    }
}
