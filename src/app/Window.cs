// The window: one start screen with larp's actions, drawn by WebView2. The page is src/web with its CSS, script, font
// and background inlined. window.larp (status, act, win) talks to this file through WebView2's postMessage.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Larp {
  sealed class Window : Form {
    const string Bridge = @"(() => {
  const view = window.chrome.webview, waiting = new Map();
  let next = 0;
  view.addEventListener('message', (e) => {
    const done = waiting.get(e.data.id);
    waiting.delete(e.data.id);
    if (done) done(e.data.r);
  });
  const call = (m, a) => new Promise((resolve) => {
    const id = ++next;
    waiting.set(id, resolve);
    view.postMessage({ id, m, a });
  });
  window.larp = Object.freeze({ status: () => call('status'), act: (name) => call('act', name), win: (what) => view.postMessage({ m: 'win', a: what }) });
  // the page's -webkit-app-region: drag areas move the window while the button is held (WebView2 ignores them in a
  // WinForms window); the nearest element that sets drag or no-drag decides
  window.addEventListener('pointerdown', (e) => {
    if (e.button !== 0) return;
    for (let el = e.target; el instanceof Element; el = el.parentElement) {
      const region = getComputedStyle(el).webkitAppRegion;
      if (region === 'no-drag') return;
      if (region !== 'drag') continue;
      e.preventDefault();
      el.setPointerCapture(e.pointerId);
      el.addEventListener('lostpointercapture', () => view.postMessage({ m: 'drag', a: false }), { once: true });
      view.postMessage({ m: 'drag', a: true });
      return;
    }
  });
})();";

    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    readonly WebView2 web = new WebView2();
    readonly Dictionary<string, Func<Result>> actions;
    bool busy, navigated, dragging;
    List<string> purged;  // after "delete everything": the folders to remove once this exe is gone

    public static void Run() {
      var window = new Window();
      window.FormClosed += (_, __) => Application.ExitThread();
      window.Start();
      Application.Run();
      // larp's AppData folder, once the window lets go of it: always after "delete everything" (this exe and its folder
      // too), and when larp is not installed (then only the window's own files are in it)
      if (window.purged != null || (!Service.Installed() && !Adapt.DnsChanged(Service.AppDir))) DeleteLater(window.purged);
    }

    Window() {
      Text = "larp";
      FormBorderStyle = FormBorderStyle.None;
      MaximizeBox = false;
      StartPosition = FormStartPosition.Manual;
      AutoScaleMode = AutoScaleMode.None;
      BackColor = Color.FromArgb(5, 5, 5);
      Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
      web.DefaultBackgroundColor = BackColor;
      web.Dock = DockStyle.Fill;
      web.TabStop = false;  // (else the window gives the page focus as a Tab press would: a ring on its first button)
      Controls.Add(web);
      actions = new Dictionary<string, Func<Result>> {
        ["install"] = Service.Install, ["uninstall"] = Service.Uninstall, ["on"] = () => Service.Turn(true),
        ["off"] = () => Service.Turn(false), ["autostart"] = Service.ToggleAutostart, ["purge"] = Purge,
      };
    }

    // the window is shown once the page is drawn (no empty frame before it)
    async void Start() {
      try {
        Directory.CreateDirectory(Service.AppDir);
        Service.RefreshAutostart();
        var loader = Path.Combine(Service.AppDir, "WebView2Loader.dll");
        var bytes = Program.Bytes("WebView2Loader.dll");
        if (!File.Exists(loader) || !File.ReadAllBytes(loader).SequenceEqual(bytes)) File.WriteAllBytes(loader, bytes);
        CoreWebView2Environment.SetLoaderDllFolderPath(Service.AppDir);
        var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(Service.AppDir, "webview"));
        await web.EnsureCoreWebView2Async(env);
      } catch (Exception e) {
        MessageBox.Show("larp needs the Microsoft Edge WebView2 Runtime: https://go.microsoft.com/fwlink/p/?LinkId=2124703\n\n" + e.Message, "larp");
        Application.ExitThread();
        return;
      }
      var core = web.CoreWebView2;
      var s = core.Settings;
      s.AreDefaultContextMenusEnabled = false;
      s.AreDevToolsEnabled = false;
      s.AreBrowserAcceleratorKeysEnabled = false;
      s.IsZoomControlEnabled = false;
      s.IsPinchZoomEnabled = false;
      s.IsStatusBarEnabled = false;
      s.IsSwipeNavigationEnabled = false;
      core.Profile.PreferredColorScheme = CoreWebView2PreferredColorScheme.Dark;
      core.NavigationStarting += (_, e) => { e.Cancel = navigated; navigated = true; };
      core.NewWindowRequested += (_, e) => e.Handled = true;
      core.NavigationCompleted += (_, __) => { if (!Visible) Show(); };
      core.WebMessageReceived += OnMessage;
      await core.AddScriptToExecuteOnDocumentCreatedAsync(Bridge);
      core.NavigateToString(PageHtml());
    }

    static string PageHtml() {
      var font = "data:font/woff2;base64," + Convert.ToBase64String(Program.Bytes("geistmono.woff2"));
      var bg = "data:image/jpeg;base64," + Convert.ToBase64String(Program.Bytes("bg.jpg"));
      var css = Program.Text("style.css").Replace("__GEISTMONO__", font).Replace("__BG__", bg);
      return Program.Text("index.html").Replace("/*__CSS__*/", css).Replace("/*__JS__*/", Program.Text("app.js"));
    }

    async void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e) {
      var msg = Json.Deserialize<Dictionary<string, object>>(e.WebMessageAsJson);
      msg.TryGetValue("a", out var arg);
      switch (msg["m"] as string) {
        case "drag":
          if (true.Equals(arg)) Drag();
          else dragging = false;
          return;
        case "win":
          if ("close".Equals(arg)) Close();
          else if ("min".Equals(arg)) WindowState = FormWindowState.Minimized;
          return;
        case "status":
          Reply(msg["id"], await Task.Run(() => new { state = Service.Status(), autostart = Service.Autostart() }));
          return;
        case "act":
          Reply(msg["id"], await Act(arg as string));
          return;
      }
    }

    void Reply(object id, object r) {
      if (!IsDisposed) web.CoreWebView2?.PostWebMessageAsJson(Json.Serialize(new { id, r }));
    }

    // one action at a time: a second click while one runs gets "busy"
    async Task<Result> Act(string name) {
      if (name == null || !actions.TryGetValue(name, out var action)) return new Result(false, "unknown action");
      if (busy) return new Result(false, "busy");
      busy = true;
      try {
        return await Task.Run(action);
      } catch (Exception err) {
        return new Result(false, err.Message.ToLowerInvariant());
      } finally {
        busy = false;
      }
    }

    // "uninstall larp and delete everything": the uninstall (service, driver, its files, start on launch, the DNS, the
    // other DPI tools as they were), larp's downloaded files (Download.cs), then larp's AppData folder (with the
    // window's WebView2 data), this exe and its folder, once the window has closed
    Result Purge() {
      var r = Service.Purge();
      if (!r.ok) return r;
      try {
        purged = Download.Clean();
      } catch (Exception) {
        purged = new List<string>();  // (larp is uninstalled: this exe and AppData still go)
      }
      BeginInvoke(new Action(async () => { await Task.Delay(200); Close(); }));
      return new Result(true, "");
    }

    // a hidden cmd deletes larp's AppData folder (and, after "delete everything", this exe and then its folders if they
    // are empty) after the app exits; it tries for 20 seconds, as the files stay locked for a moment after it closes
    static void DeleteLater(List<string> dirs) {
      var paths = new List<string> { Service.AppDir };
      if (dirs != null) paths.Add(Application.ExecutablePath);
      var del = string.Join(" & ", paths.Select((p, i) => i == 0 ? $"rmdir /s /q \"{p}\" 2>nul" : $"del /f /q \"{p}\" 2>nul")
        .Concat((dirs ?? new List<string>()).Select(d => $"rmdir \"{d}\" 2>nul")));  // (rmdir without /s: only an empty folder)
      var gone = string.Join(" ", paths.Select(p => $"if not exist \"{p}\""));
      var root = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
      Process.Start(new ProcessStartInfo(Path.Combine(root, @"System32\cmd.exe"),
        $"/d /c for /l %i in (1,1,20) do (ping -n 2 127.0.0.1 >nul & {del} & {gone} exit)") {
        UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root });
    }

    // the window follows the pointer until the page says the button is up. (Windows' own move loop does not start
    // here: the button went down in WebView2's window, which belongs to another process.)
    async void Drag() {
      if (dragging) return;
      dragging = true;
      Point from = Cursor.Position, start = Location;
      while (dragging && !IsDisposed) {
        var now = Cursor.Position;
        Location = new Point(start.X + now.X - from.X, start.Y + now.Y - from.Y);
        await Task.Delay(5);
      }
    }

    // a fixed 400x400 square (at 100% scale) with 12px round corners, no title bar, minimizable from the taskbar
    const int WS_MINIMIZEBOX = 0x20000, WS_SYSMENU = 0x80000, WM_DPICHANGED = 0x02E0;
    [DllImport("user32.dll")] static extern int GetDpiForWindow(IntPtr hwnd);
    [DllImport("gdi32.dll")] static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);

    protected override CreateParams CreateParams {
      get {
        var p = base.CreateParams;
        p.Style |= WS_MINIMIZEBOX | WS_SYSMENU;
        return p;
      }
    }

    protected override void OnHandleCreated(EventArgs e) {
      base.OnHandleCreated(e);
      Fit(GetDpiForWindow(Handle));
      CenterToScreen();
    }

    protected override void WndProc(ref Message m) {
      if (m.Msg == WM_DPICHANGED) {
        var suggested = (Rectangle)Marshal.PtrToStructure(m.LParam, typeof(Rectangle));
        Fit(m.WParam.ToInt32() & 0xFFFF);
        Location = new Point(suggested.X, suggested.Y);
        return;
      }
      base.WndProc(ref m);
    }

    void Fit(int dpi) {
      int side = 400 * dpi / 96, round = 24 * dpi / 96;
      ClientSize = new Size(side, side);
      var rgn = CreateRoundRectRgn(0, 0, side + 1, side + 1, round, round);
      Region = Region.FromHrgn(rgn);
      DeleteObject(rgn);
    }
  }
}
