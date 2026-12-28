// The larp Windows service, which runs winws: install, uninstall, on, off. Install copies the files to AppData, then
// one elevated .cmd removes any old larp service, stops other DPI tools, fixes the DNS, picks a strategy (Adapt.cs) and
// creates the service. The current user may start and stop the service, so the switch needs no UAC prompt.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace Larp {
  sealed class Result {
    public Result(bool ok, string text) { this.ok = ok; this.text = text; }
    public bool ok { get; }
    public string text { get; }
  }

  static class Service {
    const string Name = "larp";
    static readonly string[] Files = { "winws.exe", "WinDivert.dll", "WinDivert64.sys", "cygwin1.dll" };
    static readonly string LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public static readonly string AppDir = Path.Combine(LocalAppData, "larp");
    static readonly string Bin = Path.Combine(AppDir, "winws");
    static readonly string Exe = Path.Combine(Bin, "winws.exe");
    static readonly string Stage = Path.Combine(AppDir, "stage");
    static readonly string Script = Path.Combine(AppDir, "task.cmd");
    static readonly string RivalsFile = Path.Combine(AppDir, "rivals.txt");
    const string Rights = "CCLCSWRPWPLORC"; // query, start, stop. Nothing else.
    const string DefaultSddl = "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)";
    const int AccessDenied = 5;

    [DllImport("kernel32.dll")] static extern int GetOEMCP();

    static int Run(string file, string args) {
      var si = new ProcessStartInfo(file, args) { UseShellExecute = false, CreateNoWindow = true };
      using (var p = Process.Start(si)) {
        p.WaitForExit();
        return p.ExitCode;
      }
    }

    // Running, Stopped, a *Pending state, or null when the service is missing
    static ServiceControllerStatus? State(string name = Name) {
      try {
        using (var s = new ServiceController(name)) return s.Status;
      } catch (InvalidOperationException) {
        return null;
      }
    }

    static string ImagePath(string name) {
      using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name)) {
        return key?.GetValue("ImagePath", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
      }
    }

    // true when the larp service runs our copy of winws.exe
    public static bool Installed() => ImagePath(Name).IndexOf(Exe, StringComparison.OrdinalIgnoreCase) >= 0;

    // runs the lines as one .cmd as admin, hidden, through this exe. false when the UAC prompt was refused.
    // (in the console's code page, so a user folder with letters like ö or ş stays right)
    static bool Elevated(IEnumerable<string> lines) {
      Directory.CreateDirectory(AppDir);
      File.WriteAllText(Script, "@echo off\r\n" + string.Join("\r\n", lines) + "\r\n", Encoding.GetEncoding(GetOEMCP()));
      try {
        return Program.RunAsAdmin(Script);
      } finally {
        try { File.Delete(Script); } catch (IOException) { }
      }
    }

    static bool WaitFor(Func<bool> check, int ms) {
      for (var t = 0; t < ms; t += 250) {
        if (check()) return true;
        Thread.Sleep(250);
      }
      return false;
    }

    // the service the switch turns on and off: larp's, or the WARP tunnel when install chose WARP
    static string Switched() => Adapt.UsesWarp(AppDir) ? Adapt.WarpService : Name;

    public static string Status() {
      if (!Installed()) return "not installed";
      return State(Switched()) == ServiceControllerStatus.Running ? "on" : "off";
    }

    // WinDivert's driver is x64 only: on ARM Windows it loads only with test signing on, which this app does not turn on
    [DllImport("kernel32.dll")] static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    const ushort Arm64 = 0xAA64;

    static bool OnArm() {
      try {
        return IsWow64Process2(GetCurrentProcess(), out _, out var native) && native == Arm64;
      } catch (EntryPointNotFoundException) {  // (before Windows 10 1709, which had no ARM64 x64 emulation)
        return false;
      }
    }

    // services of other DPI tools (GoodbyeDPI, winws or winws2 from other installers): two of them on the same traffic
    // break it, and one still running would make the probe below pass with any strategy
    static readonly string[] Rivals = { "winws.exe", "winws2.exe", "goodbyedpi.exe" };

    static List<string> RivalServices() {
      var found = new List<string>();
      using (var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services")) {
        foreach (var name in services.GetSubKeyNames()) {
          if (name.Equals(Name, StringComparison.OrdinalIgnoreCase)) continue;
          try {
            using (var key = services.OpenSubKey(name)) {
              var image = key?.GetValue("ImagePath", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
              if (Rivals.Any(r => image.IndexOf(r, StringComparison.OrdinalIgnoreCase) >= 0)) found.Add(name);
            }
          } catch (System.Security.SecurityException) { }
        }
      }
      return found;
    }

    // how each other tool started before larp's first install turned it off ("auto", "delayed-auto" or "disabled"),
    // so uninstall can put it back. rivals.txt has one "<service>\t<start>" line for each.
    static Dictionary<string, string> ReadRivals() {
      var saved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
      try {
        foreach (var line in File.ReadAllLines(RivalsFile)) {
          var parts = line.Split('\t');
          if (parts.Length == 2) saved[parts[0]] = parts[1];
        }
      } catch (IOException) { }
      return saved;
    }

    static void SaveRivals(IEnumerable<string> rivals) {
      var saved = ReadRivals();
      foreach (var name in rivals) {
        if (saved.ContainsKey(name)) continue;  // (an earlier install turned it off: keep how it was before that)
        using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name)) {
          var start = key?.GetValue("Start") as int?;
          var delayed = key?.GetValue("DelayedAutostart") as int? == 1;
          if (start == 2) saved[name] = delayed ? "delayed-auto" : "auto";
          else if (start == 4) saved[name] = "disabled";
          else saved[name] = "demand";
        }
      }
      if (saved.Count > 0) File.WriteAllLines(RivalsFile, saved.Select(p => $"{p.Key}\t{p.Value}"));
    }

    // the "delete everything" .cmd lines that give the other tools their old start type back and start those that
    // started with Windows
    static IEnumerable<string> RestoreRivals() {
      foreach (var p in ReadRivals()) {
        if (p.Value == "demand") continue;
        yield return $"sc config \"{p.Key}\" start= {p.Value} >nul 2>&1";
        if (p.Value != "disabled") yield return $"net start \"{p.Key}\" >nul 2>&1";
      }
    }

    public static Result Install() {
      if (OnArm()) return new Result(false, "larp does not run on ARM Windows: WinDivert's driver is x64 only");
      var sid = WindowsIdentity.GetCurrent().User.Value;
      var rivals = RivalServices();
      SaveRivals(rivals);
      // the files go to AppData as this user first; the elevated .cmd copies them once the old service has stopped
      Directory.CreateDirectory(Stage);
      foreach (var f in Files) File.WriteAllBytes(Path.Combine(Stage, f), Program.Bytes(f));
      var copy = Files.Select(f => $"copy /y \"{Path.Combine(Stage, f)}\" \"{Path.Combine(Bin, f)}\" >nul");
      Func<string, IEnumerable<string>> create = args => new[] {
        $@"sc create {Name} binPath= ""\""{Exe}\"" {args}"" DisplayName= ""larp"" start= demand",
        $@"sc description {Name} ""larp: DPI bypass with winws""",
        $@"sc sdset {Name} ""{DefaultSddl}(A;;{Rights};;;{sid})""",
      };
      var lines = new List<string> {
        $"net stop {Name} >nul 2>&1",
        $"sc delete {Name} >nul 2>&1",
        // sc delete only marks the service; wait until it is really gone
        "for /l %%i in (1,1,20) do (",
        $"  sc query {Name} >nul 2>&1 || goto copy",
        "  ping -n 2 127.0.0.1 >nul",
        ")",
        ":copy",
        // (an earlier install's WARP tunnel; install makes it again if it still needs it)
        $"if exist \"{WireGuard}\" \"{WireGuard}\" /uninstalltunnelservice {Adapt.WarpTunnel}",
      };
      // the other tools stay installed but off, and do not start with Windows; then WinDivert's driver is unloaded, so
      // ours loads (GoodbyeDPI's older one is "WinDivert1.4")
      foreach (var r in rivals) {
        lines.Add($"net stop \"{r}\" >nul 2>&1");
        lines.Add($"sc config \"{r}\" start= demand >nul 2>&1");
      }
      lines.Add("taskkill /f " + string.Join(" ", Rivals.Select(r => $"/im {r}")) + " >nul 2>&1");
      lines.Add("sc stop WinDivert >nul 2>&1");
      lines.Add("sc stop WinDivert1.4 >nul 2>&1");
      lines.Add($"if not exist \"{Bin}\" mkdir \"{Bin}\"");
      lines.AddRange(copy);
      lines.Add($"del /f /q \"{Path.Combine(AppDir, "strategy.txt")}\" >nul 2>&1");  // (so a .cmd cut short is not read as done)
      lines.AddRange(Adapt.Plan(AppDir, Exe, create));
      lines.Add($"sc sdset \"{Adapt.WarpService}\" \"{DefaultSddl}(A;;{Rights};;;{sid})\" >nul 2>&1");
      var ok = Elevated(lines);
      try { Directory.Delete(Stage, true); } catch (IOException) { }
      if (!ok) return new Result(false, "permission not given");
      if (!WaitFor(Installed, 5000)) return new Result(false, "install did not finish");
      RefreshAutostart();
      var problem = Adapt.Problem(AppDir);
      var off = rivals.Count > 0 ? $" (stopped {string.Join(", ", rivals)})" : "";
      return new Result(true, (problem ?? "larp is installed. it is off.") + off);
    }

    public static Result Uninstall() => Remove(false);

    // "delete everything": the uninstall, and the other tools and Windows' DNS-over-HTTPS entries back as they were
    public static Result Purge() => Remove(true);

    static Result Remove(bool all) {
      var r = RemoveService(all);
      if (r.ok) SetAutostart(false);
      return r;
    }

    // true while any part of an install is still on this PC
    static bool Leftovers() =>
      State() != null || State(Adapt.DnsService) != null || State(Adapt.WarpService) != null || Adapt.DnsChanged(AppDir)
      || File.Exists(RivalsFile) || Directory.Exists(Bin) || Adapt.WireGuardAdded(AppDir);

    static Result RemoveService(bool all) {
      if (!Leftovers()) return new Result(true, "larp is not installed");
      var lines = new List<string> {
        $"net stop {Name} >nul 2>&1",
        $"sc delete {Name} >nul 2>&1",
      };
      lines.Add("sc stop WinDivert >nul 2>&1");
      lines.AddRange(Adapt.DnsLines(AppDir, all ? "purge" : "reset"));  // (the DNS as it was before install, if install changed it)
      lines.Add(Adapt.WarpLine(AppDir, "remove"));
      lines.Add("ping -n 2 127.0.0.1 >nul");
      lines.Add($"if exist \"{Bin}\" rmdir /s /q \"{Bin}\"");
      if (all) lines.AddRange(RestoreRivals());
      if (!Elevated(lines)) return new Result(false, "permission not given");
      if (!WaitFor(() => State() == null, 10000)) return new Result(false, "uninstall did not finish");
      ClearAppDir();
      return new Result(true, "larp is uninstalled");
    }

    // everything in AppData but what the open window holds (its WebView2 folder and loader); those go when it closes
    static void ClearAppDir() {
      if (!Directory.Exists(AppDir)) return;
      foreach (var dir in Directory.GetDirectories(AppDir)) {
        try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
      }
      foreach (var file in Directory.GetFiles(AppDir)) {
        try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
      }
    }

    // start or stop; asks for admin only when this user may not (a service made by another program)
    public static Result Turn(bool on) {
      if (!Installed()) return new Result(false, "install larp first");
      var target = on ? ServiceControllerStatus.Running : ServiceControllerStatus.Stopped;
      var done = new Result(true, on ? "larp is on" : "larp is off");
      var service = Switched();
      if (State(service) == target) return done;
      var verb = on ? "start" : "stop";
      if (Run("sc.exe", $"{verb} \"{service}\"") == AccessDenied && !Elevated(new[] { $"sc {verb} \"{service}\"" })) {
        return new Result(false, "permission not given");
      }
      if (!WaitFor(() => State(service) == target, 10000)) return new Result(false, on ? "larp did not start" : "larp did not stop");
      return done;
    }

    // autostart: a value in this user's Run key runs "larp.exe --start" at sign-in, which starts the service without a
    // window or a UAC prompt (install gave this user the right). It runs a copy of this exe in AppData, so it still works
    // when the downloaded one is moved, and Windows' list of startup apps shows it as "larp".
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    // Task Manager and Settings turn a startup app off here and leave its Run value: an odd first byte means off
    const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    static readonly string Sys = Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows", "System32");
    static readonly string StartupExe = Path.Combine(AppDir, "larp.exe");
    static string RunCmd() => $"\"{StartupExe}\" --start";
    static readonly string WireGuard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WireGuard", "wireguard.exe");

    public static bool Autostart() {
      using (var run = Registry.CurrentUser.OpenSubKey(RunKey))
      using (var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey)) {
        if (run?.GetValue(Name) == null) return false;
        var flag = approved?.GetValue(Name) as byte[];
        return flag == null || flag.Length == 0 || (flag[0] & 1) == 0;
      }
    }

    // what "larp.exe --start" does
    public static int StartQuietly() => Installed() ? Run(Path.Combine(Sys, "sc.exe"), $"start \"{Switched()}\"") : 1;

    static void CopyStartupExe() {
      var self = Assembly.GetExecutingAssembly().Location;
      if (self.Equals(StartupExe, StringComparison.OrdinalIgnoreCase)) return;
      var bytes = File.ReadAllBytes(self);
      if (File.Exists(StartupExe) && File.ReadAllBytes(StartupExe).SequenceEqual(bytes)) return;
      Directory.CreateDirectory(AppDir);
      File.WriteAllBytes(StartupExe, bytes);
    }

    // when the window opens: a Run value from an older larp (it ran sc.exe through conhost.exe) and the copy become this
    // version's. Whether Windows runs it stays as it was.
    public static void RefreshAutostart() {
      try {
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true)) {
          if (key?.GetValue(Name) == null || !Installed()) return;
          CopyStartupExe();
          key.SetValue(Name, RunCmd(), RegistryValueKind.String);
        }
      } catch (Exception e) when (e is UnauthorizedAccessException || e is IOException || e is System.Security.SecurityException) { }
    }

    static Result SetAutostart(bool on) {
      if (on && !Installed()) return new Result(false, "install larp first");
      try {
        if (on) CopyStartupExe();
        using (var key = Registry.CurrentUser.CreateSubKey(RunKey)) {
          if (on) key.SetValue(Name, RunCmd(), RegistryValueKind.String);
          else key.DeleteValue(Name, false);
        }
        // (without a value there, Windows runs the Run value)
        using (var key = Registry.CurrentUser.OpenSubKey(ApprovedKey, true)) key?.DeleteValue(Name, false);
        if (!on) File.Delete(StartupExe);
      } catch (Exception e) when (e is UnauthorizedAccessException || e is IOException || e is System.Security.SecurityException) {
        if (Autostart() != on) return new Result(false, "autostart could not change");
      }
      return new Result(true, on ? "start on launch is on" : "start on launch is off");
    }

    public static Result ToggleAutostart() => SetAutostart(!Autostart());
  }
}
