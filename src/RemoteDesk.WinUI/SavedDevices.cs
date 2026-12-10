using System.Text.Json;

namespace RemoteDesk.WinUI;

internal sealed record SavedDevice(string Id, string Name)
{
    public static bool ValidId(string? value) =>
        value is { Length: 9 } && value.All(char.IsAsciiDigit);
}

internal sealed class SavedDevices(string path)
{
    public List<SavedDevice> Load()
    {
        try
        {
            using var input = File.OpenRead(path);
            var devices = JsonSerializer.Deserialize<List<SavedDevice>>(input);
            var ids = new HashSet<string>();
            if (devices == null || devices.Any(d => d == null || !SavedDevice.ValidId(d.Id)
                || string.IsNullOrWhiteSpace(d.Name) || !ids.Add(d.Id)))
                throw new JsonException("Invalid device list.");
            return devices;
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    public void Save(List<SavedDevice> devices)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = File.Create(temporary))
                JsonSerializer.Serialize(output, devices);
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }
}
