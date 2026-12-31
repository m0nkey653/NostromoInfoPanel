using System.Runtime.InteropServices;
using System.Text.Json;
using NostromoInfoPanel;

// "--sensors" prints every available reading and what the panel would show, then exits.
if (args.Contains("--sensors"))
{
    ParentConsole.Attach();
    using var sensors = new SensorReader();
    sensors.Read();
    Thread.Sleep(1000);
    var values = sensors.Read();
    Console.WriteLine(sensors.Describe());
    Console.WriteLine(JsonSerializer.Serialize(values, new JsonSerializerOptions { WriteIndented = true }));
    return;
}

var ui = new Thread(() =>
{
    ApplicationConfiguration.Initialize();
    Application.Run(new PanelForm());
});
ui.SetApartmentState(ApartmentState.STA);
ui.Start();
ui.Join();

/// <summary>A windowed app has no console of its own, so printing needs the one it was started from.</summary>
internal static partial class ParentConsole
{
    public static void Attach() => AttachConsole(-1); // fails harmlessly if there is none

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(int process);
}
