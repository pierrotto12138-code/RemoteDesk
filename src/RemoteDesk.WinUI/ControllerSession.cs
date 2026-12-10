using System.Buffers;
using System.Runtime.InteropServices;

namespace RemoteDesk.WinUI;

internal sealed class ControllerSession
{
    private const string Library = "RemoteDeskController.dll";
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern nint rd_open([MarshalAs(UnmanagedType.LPUTF8Str)] string device,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string password, [MarshalAs(UnmanagedType.LPUTF8Str)] string logs,
        string server, int port);
    [DllImport(Library)] private static extern int rd_poll(nint handle, out nint data, out int width, out int height);
    [DllImport(Library)] private static extern int rd_key(nint handle, int key, int down);
    [DllImport(Library)] private static extern int rd_pointer(nint handle, float x, float y, int flag, int wheel);
    [DllImport(Library)] private static extern void rd_release(nint handle);
    [DllImport(Library)] private static extern void rd_close(nint handle);

    internal sealed record Picture(int Width, int Height, byte[] Pixels) : IDisposable
    {
        public void Dispose() => ArrayPool<byte>.Shared.Return(Pixels);
    }

    private enum Kind { Move, Pointer, Key, Release }
    private readonly record struct Input(Kind Kind, int Code, int Value, float X, float Y);
    private readonly object gate = new();
    private readonly List<Input> inputs = new();
    private Picture? picture;
    private volatile bool stopping;
    private volatile int status;
    public int Status => status;
    public Task Completion { get; }

    public ControllerSession(string device, string password)
    {
        // All calls into one native session are serialized on one OS thread.
        Completion = Task.Factory.StartNew(() =>
        {
            var initialPassword = password;
            password = "";
            Run(device, ref initialPassword);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public Picture? TakePicture() => Interlocked.Exchange(ref picture, null);
    public void Key(int key, bool down) => Enqueue(new(Kind.Key, key, down ? 1 : 0, 0, 0));
    public void Pointer(float x, float y, int flag, int wheel = 0)
        => Enqueue(new(flag == 0 ? Kind.Move : Kind.Pointer, flag, wheel, x, y));
    public void Release() => Enqueue(new(Kind.Release, 0, 0, 0, 0));

    private void Enqueue(Input input)
    {
        lock (gate)
        {
            if (stopping) return;
            if (input.Kind == Kind.Release || inputs.Count >= 256)
            {
                inputs.Clear();
                inputs.Add(new(Kind.Release, 0, 0, 0, 0));
                if (input.Kind == Kind.Release) return;
            }
            if (input.Kind == Kind.Move && inputs.Count > 0 && inputs[^1].Kind == Kind.Move)
                inputs[^1] = input;
            else inputs.Add(input);
        }
    }

    public void Stop()
    {
        stopping = true;
        lock (gate) Monitor.PulseAll(gate);
    }

    private void Run(string device, ref string password)
    {
        nint handle = 0;
        var batch = new List<Input>();
        try
        {
            string logs = Path.Combine(AppPaths.DataRoot, "controller");
            Directory.CreateDirectory(logs);
            if (stopping) return;
            handle = rd_open(device, password, logs, "", 9099);
            password = "";
            if (handle == 0) { status = -1; return; }
            while (!stopping)
            {
                lock (gate) { batch.AddRange(inputs); inputs.Clear(); }
                foreach (var input in batch)
                {
                    if (input.Kind == Kind.Release) rd_release(handle);
                    else if (input.Kind == Kind.Key) rd_key(handle, input.Code, input.Value);
                    else rd_pointer(handle, input.X, input.Y, input.Code, input.Value);
                }
                batch.Clear();
                int result = rd_poll(handle, out var data, out int w, out int h);
                if (result < 0) { status = result; return; }
                if (result == 2)
                {
                    int size = checked(w * h * 4);
                    var bytes = ArrayPool<byte>.Shared.Rent(size);
                    Marshal.Copy(data, bytes, 0, size);
                    Interlocked.Exchange(ref picture, new Picture(w, h, bytes))?.Dispose();
                }
                status = result;
                lock (gate) { if (!stopping) Monitor.Wait(gate, 15); }
            }
        }
        catch (DllNotFoundException) { status = -7; }
        catch (BadImageFormatException) { status = -7; }
        catch (EntryPointNotFoundException) { status = -7; }
        catch (Exception) { status = -1; }
        finally
        {
            password = "";
            if (handle != 0) rd_close(handle);
            TakePicture()?.Dispose();
        }
    }
}
