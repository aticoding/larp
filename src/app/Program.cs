// larp.exe opens the window. Started as admin with "--run <file.cmd>", it runs install's or uninstall's .cmd hidden
// instead, so the UAC prompt says "larp". With "--start" it only starts the service (start on launch).
// The WebView2 SDK and the winws files are gzipped inside the exe (larp.csproj).
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Forms;

namespace Larp {
  static class Program {
    [STAThread]
    static int Main(string[] args) {
      if (args.Length == 2 && args[0] == "--run") return RunCmd(args[1]);
      if (args.Length == 1 && args[0] == "--start") return Service.StartQuietly();
      AppDomain.CurrentDomain.AssemblyResolve += (_, e) => {
        var dll = new AssemblyName(e.Name).Name + ".dll";
        return Has(dll) ? Assembly.Load(Bytes(dll)) : null;
      };
      ShowWindow();
      return 0;
    }

    // (its own method: the WebView2 types load only once AssemblyResolve is set)
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ShowWindow() {
      Application.EnableVisualStyles();
      Application.SetCompatibleTextRenderingDefault(false);
      Window.Run();
    }

    static int RunCmd(string script) {
      var cmd = Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\cmd.exe");
      var si = new ProcessStartInfo(cmd, "/d /c \"\"" + script + "\"\"") { UseShellExecute = false, CreateNoWindow = true };
      using (var p = Process.Start(si)) {
        p.WaitForExit();
        return p.ExitCode;
      }
    }

    // runs this exe as admin with the .cmd, hidden, and waits. false when the UAC prompt was refused.
    public static bool RunAsAdmin(string script) {
      var si = new ProcessStartInfo(Application.ExecutablePath, "--run \"" + script + "\"") {
        UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
      try {
        using (var p = Process.Start(si)) p.WaitForExit();
        return true;
      } catch (Win32Exception) {
        return false;
      }
    }

    static bool Has(string name) => Assembly.GetExecutingAssembly().GetManifestResourceInfo(name) != null;

    public static byte[] Bytes(string name) {
      using (var gz = new GZipStream(Assembly.GetExecutingAssembly().GetManifestResourceStream(name), CompressionMode.Decompress))
      using (var mem = new MemoryStream()) {
        gz.CopyTo(mem);
        return mem.ToArray();
      }
    }

    public static string Text(string name) => System.Text.Encoding.UTF8.GetString(Bytes(name));
  }
}
