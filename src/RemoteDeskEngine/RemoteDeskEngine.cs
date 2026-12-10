using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

// RemoteDeskEngine: minimal presence/password and guarded configuration bridge.
// Config writes are refused while CrossDeskService is running.
public sealed class RemoteDeskEngineService : ServiceBase
{
    private const string ServiceNameValue = "RemoteDeskEngine";
    private const string PipeNameValue = "RemoteDeskEngine";
    private const string StatusPath = @"C:\ProgramData\CrossDeskUnattended\status.json";
    private const string ConfigPath = @"C:\ProgramData\CrossDeskUnattended\host\config.ini";
    // 日志放在引擎自己所在的目录下（安装后是 <安装目录>\Engine\logs），不再写 ProgramData
    private static readonly string LogPath = ResolveLogPath();

    private Thread worker;
    private volatile bool stopping;
    private NamedPipeServerStream currentPipe;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    public RemoteDeskEngineService()
    {
        ServiceName = ServiceNameValue;
        CanStop = true;
        CanShutdown = true;
        AutoLog = false;
    }

    protected override void OnStart(string[] args)
    {
        Log("service start");
        StartWorker();
    }

    protected override void OnStop()
    {
        Log("service stop");
        StopWorker();
    }

    protected override void OnShutdown()
    {
        StopWorker();
        base.OnShutdown();
    }

    public void StartConsole()
    {
        StartWorker();
    }

    public void StopConsole()
    {
        StopWorker();
    }

    private void StartWorker()
    {
        stopping = false;
        worker = new Thread(RunLoop);
        worker.IsBackground = true;
        worker.Start();
    }

    private void StopWorker()
    {
        stopping = true;
        try
        {
            NamedPipeServerStream pipe = currentPipe;
            if (pipe != null) pipe.Dispose();
        }
        catch { }
        try
        {
            if (worker != null) worker.Join(5000);
        }
        catch { }
    }

    private void RunLoop()
    {
        while (!stopping)
        {
            try
            {
                using (NamedPipeServerStream pipe = CreatePipe())
                {
                    currentPipe = pipe;
                    if (!WaitForConnection(pipe))
                    {
                        currentPipe = null;
                        continue;
                    }
                    string command = ReadMessage(pipe);
                    if (command == null)
                    {
                        currentPipe = null;
                        continue;
                    }
                    string response = Handle(command);
                    if (!WriteMessage(pipe, response))
                    {
                        currentPipe = null;
                        continue;
                    }
                    currentPipe = null;
                }
            }
            catch (Exception ex)
            {
                currentPipe = null;
                if (!stopping)
                {
                    Log("worker error: " + ex.GetType().Name + ": " + ex.Message);
                    Thread.Sleep(250);
                }
            }
        }
    }

    private static NamedPipeServerStream CreatePipe()
    {
        PipeSecurity security = new PipeSecurity();
        SecurityIdentifier system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        SecurityIdentifier admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        security.AddAccessRule(new PipeAccessRule(system, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(admins, PipeAccessRights.FullControl, AccessControlType.Allow));

        // Only the user logged into the active console session may read the
        // password. The service runs as LocalSystem and can query that token.
        IntPtr token;
        uint sessionId = WTSGetActiveConsoleSessionId();
        if (sessionId != 0xFFFFFFFF && WTSQueryUserToken(sessionId, out token))
        {
            try
            {
                using (WindowsIdentity identity = new WindowsIdentity(token))
                    security.AddAccessRule(new PipeAccessRule(identity.User, PipeAccessRights.ReadWrite, AccessControlType.Allow));
            }
            finally
            {
                CloseHandle(token);
            }
        }
        else
        {
            // Fallback for unusual sessions: local interactive users only.
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
                PipeAccessRights.ReadWrite,
                AccessControlType.Allow));
        }
        return new NamedPipeServerStream(
            PipeNameValue,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Message,
            PipeOptions.Asynchronous,
            4096,
            4096,
            security);
    }

    private bool WaitForConnection(NamedPipeServerStream pipe)
    {
        IAsyncResult ar = pipe.BeginWaitForConnection(null, null);
        while (!ar.AsyncWaitHandle.WaitOne(500))
        {
            if (stopping) return false;
        }
        try
        {
            pipe.EndWaitForConnection(ar);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ReadMessage(NamedPipeServerStream pipe)
    {
        byte[] buffer = new byte[4096];
        try
        {
            IAsyncResult ar = pipe.BeginRead(buffer, 0, buffer.Length, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(2000))
            {
                pipe.Dispose();
                return null;
            }
            int read = pipe.EndRead(ar);
            return read <= 0 ? null : Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool WriteMessage(NamedPipeServerStream pipe, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        try
        {
            IAsyncResult ar = pipe.BeginWrite(bytes, 0, bytes.Length, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(2000))
            {
                pipe.Dispose();
                return false;
            }
            pipe.EndWrite(ar);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string Handle(string command)
    {
        string normalized = (command ?? "").Trim().ToLowerInvariant();
        if (normalized == "host-presence") return BuildPresence();
        if (normalized == "sas") return ForwardToCrossDesk("sas");
        if (normalized.StartsWith("change-password:"))
            return ForwardToHostBridge("change-password:" + command.Substring("change-password:".Length));
        if (normalized == "host-bridge-ping") return ForwardToHostBridge("ping");
        if (normalized == "get-config") return BuildConfigJson();
        if (normalized.StartsWith("set-config:"))
        {
            if (Process.GetProcessesByName("crossdesk_service").Length > 0)
                return "{\"ok\":false,\"error\":\"stop_crossdesk_first\"}";
            return SetConfig(command.Substring("set-config:".Length));
        }
        if (normalized == "ping" || normalized == "status")
            return "{\"ok\":true,\"service\":\"RemoteDeskEngine\"}";
        return "{\"ok\":false,\"error\":\"unknown_command\"}";
    }

    private static readonly string[] ConfigKeys =
    {
        "enable_privacy_screen",
        "privacy_local_unlock_allowed",
        "privacy_black_screen",
        "lock_on_disconnect",
        "mouse_sensitivity_percent"
    };

    private static Dictionary<string, string> ReadSettings()
    {
        var values = new Dictionary<string, string>();
        if (!File.Exists(ConfigPath))
            return values;

        bool inSettings = false;
        foreach (string raw in File.ReadAllLines(ConfigPath))
        {
            string line = raw.Trim();
            if (line.StartsWith("[") && line.EndsWith("]"))
            {
                inSettings = string.Equals(line, "[Settings]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inSettings || line.Length == 0 || line.StartsWith(";") || line.StartsWith("#"))
                continue;
            int separator = line.IndexOf('=');
            if (separator <= 0)
                continue;
            values[line.Substring(0, separator).Trim().ToLowerInvariant()] =
                line.Substring(separator + 1).Trim();
        }
        return values;
    }

    private static string BuildConfigJson()
    {
        try
        {
            Dictionary<string, string> settings = ReadSettings();
            var selected = new Dictionary<string, string>();
            foreach (string key in ConfigKeys)
            {
                string value;
                if (settings.TryGetValue(key, out value))
                    selected[key] = value;
            }
            return new JavaScriptSerializer().Serialize(new Dictionary<string, object>
            {
                { "ok", true },
                { "config", selected },
                { "restart_required", true }
            });
        }
        catch (Exception error)
        {
            Log("config read error: " + error.GetType().Name + ": " + error.Message);
            return "{\"ok\":false,\"error\":\"config_unavailable\"}";
        }
    }

    private static string SetConfig(string assignment)
    {
        try
        {
            int separator = assignment.IndexOf('=');
            if (separator <= 0)
                return "{\"ok\":false,\"error\":\"invalid_config\"}";
            string key = assignment.Substring(0, separator).Trim().ToLowerInvariant();
            string value = assignment.Substring(separator + 1).Trim();
            string normalizedValue = value.ToLowerInvariant();
            if (Array.IndexOf(ConfigKeys, key) < 0)
                return "{\"ok\":false,\"error\":\"unsupported_config\"}";
            if (key == "mouse_sensitivity_percent")
            {
                int percent;
                if (!int.TryParse(value, out percent) || percent < 10 || percent > 300)
                    return "{\"ok\":false,\"error\":\"invalid_value\"}";
            }
            else if (key == "file_transfer_save_path")
            {
                if (value.Length > 0 && !Path.IsPathRooted(value))
                    return "{\"ok\":false,\"error\":\"invalid_value\"}";
            }
            else if (normalizedValue != "true" && normalizedValue != "false")
            {
                return "{\"ok\":false,\"error\":\"invalid_value\"}";
            }

            string[] lines = File.ReadAllLines(ConfigPath);
            bool inSettings = false;
            bool replaced = false;
            int insertAt = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    if (inSettings) { insertAt = i; break; }
                    inSettings = string.Equals(line, "[Settings]", StringComparison.OrdinalIgnoreCase);
                    if (inSettings) insertAt = i + 1;
                    continue;
                }
                if (!inSettings)
                    continue;
                int equals = line.IndexOf('=');
                if (equals <= 0)
                    continue;
                if (string.Equals(line.Substring(0, equals).Trim(), key, StringComparison.OrdinalIgnoreCase))
                {
                    lines[i] = key + " = " + (key == "file_transfer_save_path" ? value : normalizedValue);
                    replaced = true;
                    break;
                }
                insertAt = i + 1;
            }
            if (!replaced)
            {
                if (insertAt < 0)
                    return "{\"ok\":false,\"error\":\"config_key_missing\"}";
                var updated = new List<string>(lines);
                updated.Insert(insertAt, key + " = " + (key == "file_transfer_save_path" ? value : normalizedValue));
                lines = updated.ToArray();
            }

            File.Copy(ConfigPath, ConfigPath + ".remotedesk.bak", true);
            File.WriteAllLines(ConfigPath, lines);
            return "{\"ok\":true,\"restart_required\":true}";
        }
        catch (Exception error)
        {
            Log("config write error: " + error.GetType().Name + ": " + error.Message);
            return "{\"ok\":false,\"error\":\"config_write_failed\"}";
        }
    }

    private static string ForwardToHostBridge(string command)
    {
        try
        {
            using (var pipe = new NamedPipeClientStream(".", "RemoteDeskHost", PipeDirection.InOut))
            {
                pipe.Connect(1500);
                pipe.ReadMode = PipeTransmissionMode.Message;
                byte[] request = Encoding.UTF8.GetBytes(command);
                pipe.Write(request, 0, request.Length);
                pipe.Flush();
                byte[] buffer = new byte[4096];
                int read = pipe.Read(buffer, 0, buffer.Length);
                return Encoding.UTF8.GetString(buffer, 0, read);
            }
        }
        catch (Exception error)
        {
            Log("host bridge error: " + error.GetType().Name + ": " + error.Message);
            return "{\"ok\":false,\"error\":\"host_bridge_unavailable\"}";
        }
    }

    private static string ForwardToCrossDesk(string command)
    {
        try
        {
            using (var pipe = new NamedPipeClientStream(".", "CrossDeskService", PipeDirection.InOut))
            {
                pipe.Connect(1500);
                pipe.ReadMode = PipeTransmissionMode.Message;
                byte[] request = Encoding.UTF8.GetBytes(command);
                pipe.Write(request, 0, request.Length);
                pipe.Flush();
                byte[] buffer = new byte[4096];
                int read = pipe.Read(buffer, 0, buffer.Length);
                return Encoding.UTF8.GetString(buffer, 0, read);
            }
        }
        catch (Exception error)
        {
            Log("forward error: " + error.GetType().Name + ": " + error.Message);
            return "{\"ok\":false,\"error\":\"crossdesk_unavailable\"}";
        }
    }

    private static string BuildPresence()
    {
        try
        {
            if (!File.Exists(StatusPath))
                return "{\"ok\":false,\"error\":\"host_status_pending\"}";

            JavaScriptSerializer serializer = new JavaScriptSerializer();
            Dictionary<string, object> status =
                serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(StatusPath));
            if (status == null)
                return "{\"ok\":false,\"error\":\"host_status_pending\"}";

            bool online = false;
            object onlineValue;
            if (status.TryGetValue("online", out onlineValue) && onlineValue != null)
                online = Convert.ToBoolean(onlineValue);

            long updated = 0;
            object updatedValue;
            if (status.TryGetValue("updated_at", out updatedValue) && updatedValue != null)
                updated = Convert.ToInt64(updatedValue);

            long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            if (updated <= 0 || now - updated > 15) online = false;

            string deviceId = "";
            object deviceValue;
            if (status.TryGetValue("device_id", out deviceValue) && deviceValue != null)
                deviceId = Convert.ToString(deviceValue);

            string password = "";
            object passwordValue;
            if (status.TryGetValue("password", out passwordValue) && passwordValue != null)
                password = Convert.ToString(passwordValue);

            int sessionId = 0;
            object sessionValue;
            if (status.TryGetValue("session_id", out sessionValue) && sessionValue != null)
                sessionId = Convert.ToInt32(sessionValue);

            Dictionary<string, object> response = new Dictionary<string, object>();
            response["ok"] = true;
            response["online"] = online;
            response["session_id"] = sessionId;
            response["device_id"] = deviceId;
            response["password"] = password;
            return serializer.Serialize(response);
        }
        catch (Exception ex)
        {
            Log("presence error: " + ex.GetType().Name + ": " + ex.Message);
            return "{\"ok\":false,\"error\":\"host_status_unavailable\"}";
        }
    }

    private static string Query(string command)
    {
        using (NamedPipeClientStream pipe = new NamedPipeClientStream(".", PipeNameValue, PipeDirection.InOut))
        {
            pipe.Connect(2000);
            pipe.ReadMode = PipeTransmissionMode.Message;
            byte[] bytes = Encoding.UTF8.GetBytes(command);
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
            byte[] buffer = new byte[4096];
            int read = pipe.Read(buffer, 0, buffer.Length);
            return Encoding.UTF8.GetString(buffer, 0, read);
        }
    }

    private static string ResolveLogPath()
    {
        try
        {
            string exe = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
            string directory = Path.GetDirectoryName(exe);
            if (!string.IsNullOrEmpty(directory)) return Path.Combine(directory, "logs", "engine.log");
        }
        catch { }
        return @"C:\ProgramData\RemoteDeskEngine\engine.log";
    }

    private static void Log(string message)
    {
        try
        {
            string directory = Path.GetDirectoryName(LogPath);
            if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
            File.AppendAllText(LogPath, DateTime.Now.ToString("o") + " " + message + Environment.NewLine);
        }
        catch { }
    }

    private static string Quote(string value)
    {
        return "\"" + value.Replace("\"", "\\\"") + "\"";
    }

    private static int RunSc(string arguments)
    {
        ProcessStartInfo info = new ProcessStartInfo("sc.exe", arguments);
        info.UseShellExecute = false;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.CreateNoWindow = true;
        using (Process process = Process.Start(info))
        {
            string output = process.StandardOutput.ReadToEnd();
            string error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (!String.IsNullOrEmpty(output)) Console.Write(output);
            if (!String.IsNullOrEmpty(error)) Console.Error.Write(error);
            return process.ExitCode;
        }
    }

    private static int Install()
    {
        string exe = Process.GetCurrentProcess().MainModule.FileName;
        string binPath = Quote(exe) + " --service";
        int code = RunSc("create " + ServiceNameValue + " binPath= " + Quote(binPath) + " start= auto obj= LocalSystem DisplayName= " + Quote("RemoteDesk Engine"));
        if (code != 0 && code != 1073) return code;
        RunSc("description " + ServiceNameValue + " " + Quote("Read-only presence bridge for the CrossDesk headless host"));
        return RunSc("start " + ServiceNameValue);
    }

    private static int Uninstall()
    {
        RunSc("stop " + ServiceNameValue);
        return RunSc("delete " + ServiceNameValue);
    }

    public static int Main(string[] args)
    {
        string command = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        if (command == "--service")
        {
            ServiceBase.Run(new RemoteDeskEngineService());
            return 0;
        }
        if (command == "--console")
        {
            RemoteDeskEngineService service = new RemoteDeskEngineService();
            service.StartConsole();
            Console.WriteLine("RemoteDeskEngine console mode. Press Ctrl+C to stop.");
            ManualResetEvent stop = new ManualResetEvent(false);
            Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                stop.Set();
            };
            stop.WaitOne();
            service.StopConsole();
            return 0;
        }
        if (command == "--host-presence")
        {
            Console.WriteLine(Query("host-presence"));
            return 0;
        }
        if (command == "--ping")
        {
            Console.WriteLine(Query("ping"));
            return 0;
        }
        if (command == "--install")
        {
            return Install();
        }
        if (command == "--uninstall")
        {
            return Uninstall();
        }
        Console.WriteLine("RemoteDeskEngine");
        Console.WriteLine("  --service         Run as a Windows service");
        Console.WriteLine("  --console         Run the pipe server in console mode");
        Console.WriteLine("  --install         Install and start the service");
        Console.WriteLine("  --uninstall       Stop and delete the service");
        Console.WriteLine("  --host-presence   Query the local pipe");
        Console.WriteLine("  --ping            Ping the local pipe");
        return 1;
    }
}


