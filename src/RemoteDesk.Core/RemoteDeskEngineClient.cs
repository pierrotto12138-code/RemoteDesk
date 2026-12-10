using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.RegularExpressions;

namespace RemoteDesk
{
    internal sealed class RemoteDeskEngineSnapshot
    {
        public bool Available { get; set; }
        public bool Online { get; set; }
        public string DeviceId { get; set; }
        public string Password { get; set; }
        public int SessionId { get; set; }
        public string Error { get; set; }

        public string StatusText
        {
            get
            {
                if (!Available)
                    return "未运行";
                if (!string.IsNullOrEmpty(Error))
                    return Error == "host_status_pending" ? "等待宿主机上线" : "查询失败：" + Error;
                return Online ? "在线" : "引擎在线，宿主未在线";
            }
        }

        public string DeviceText
        {
            get
            {
                if (!Available || string.IsNullOrEmpty(DeviceId))
                    return "设备 ID 未获取";
                return "设备 ID  " + DeviceId;
            }
        }
    }

    internal static class RemoteDeskEngineClient
    {
        private const string PipeName = "RemoteDeskEngine";

        public static RemoteDeskEngineSnapshot Inspect(int timeoutMs = 350)
        {
            var snapshot = new RemoteDeskEngineSnapshot();
            try
            {
                using (var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
                {
                    pipe.Connect(timeoutMs);
                    pipe.ReadMode = PipeTransmissionMode.Message;
                    byte[] command = Encoding.UTF8.GetBytes("host-presence");
                    pipe.Write(command, 0, command.Length);
                    pipe.Flush();
                    byte[] buffer = new byte[4096];
                    int read = pipe.Read(buffer, 0, buffer.Length);
                    string json = Encoding.UTF8.GetString(buffer, 0, read);
                    snapshot.Available = true;
                    snapshot.Online = Regex.IsMatch(json, "\"online\"\\s*:\\s*true", RegexOptions.IgnoreCase);

                    Match device = Regex.Match(json, "\"device_id\"\\s*:\\s*\"([^\"]*)\"");
                    if (device.Success)
                        snapshot.DeviceId = device.Groups[1].Value;

                    Match password = Regex.Match(json, "\"password\"\\s*:\\s*\"([^\"]*)\"");
                    if (password.Success)
                        snapshot.Password = password.Groups[1].Value;

                    Match session = Regex.Match(json, "\"session_id\"\\s*:\\s*(\\d+)");
                    int sessionId;
                    if (session.Success && int.TryParse(session.Groups[1].Value, out sessionId))
                        snapshot.SessionId = sessionId;

                    Match error = Regex.Match(json, "\"error\"\\s*:\\s*\"([^\"]*)\"");
                    if (error.Success)
                        snapshot.Error = error.Groups[1].Value;

                    return snapshot;
                }
            }
            catch (Exception error)
            {
                snapshot.Available = false;
                snapshot.Error = "服务未运行或管道不可用";
                if (!(error is TimeoutException || error is IOException || error is UnauthorizedAccessException || error is InvalidOperationException))
                    Log.Exception(error, "查询 RemoteDesk Engine");
                return snapshot;
            }
        }
        public static string GetConfig()
        {
            return SendCommand("get-config", 3000);
        }

        public static string SendSas()
        {
            return SendCommand("sas", 3000);
        }

        public static string ChangePassword(string password)
        {
            return SendCommand("change-password:" + (password ?? ""), 4000);
        }

        public static string SetConfig(string key, bool value)
        {
            return SendCommand("set-config:" + key + "=" + (value ? "true" : "false"), 5000);
        }

        public static string SetConfig(string key, int value)
        {
            return SendCommand("set-config:" + key + "=" + value.ToString(System.Globalization.CultureInfo.InvariantCulture), 5000);
        }

        public static string SetConfig(string key, string value)
        {
            return SendCommand("set-config:" + key + "=" + (value ?? ""), 5000);
        }

        private static string SendCommand(string command, int timeoutMs)
        {
            try
            {
                using (var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
                {
                    pipe.Connect(timeoutMs);
                    pipe.ReadMode = PipeTransmissionMode.Message;
                    byte[] request = Encoding.UTF8.GetBytes(command);
                    pipe.Write(request, 0, request.Length);
                    pipe.Flush();
                    byte[] buffer = new byte[4096];
                    int read = pipe.Read(buffer, 0, buffer.Length);
                    return Encoding.UTF8.GetString(buffer, 0, read);
                }
            }
            catch (Exception error) when (error is TimeoutException || error is IOException ||
                                          error is UnauthorizedAccessException || error is InvalidOperationException)
            {
                return "{\"ok\":false,\"error\":\"engine_unavailable\"}";
            }
        }
    }
}
