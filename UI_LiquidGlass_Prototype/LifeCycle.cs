using System;
using System.IO;
using System.Windows;

public class LifeCycleTest {
    public static void Log(string msg) {
        File.AppendAllText("F:\\lifecycle.txt", "[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + msg + "\r\n");
    }

    [STAThread]
    public static void Main() {
        File.WriteAllText("F:\\lifecycle.txt", "Starting Main\r\n");
        try {
            Application app = new Application();
            LiquidGlassApp win = new LiquidGlassApp();
            win.SourceInitialized += (s, e) => Log("Event: SourceInitialized");
            win.Loaded += (s, e) => Log("Event: Loaded");
            win.Activated += (s, e) => Log("Event: Activated");
            win.Closing += (s, e) => Log("Event: Closing, cancel=" + e.Cancel);
            win.Closed += (s, e) => Log("Event: Closed");
            win.Unloaded += (s, e) => Log("Event: Unloaded");

            Log("Calling app.Run(win)...");
            app.Run(win);
            Log("app.Run returned normally.");
        } catch (Exception ex) {
            Log("Exception: " + ex);
        }
    }
}
