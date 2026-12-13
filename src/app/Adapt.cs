// Install adapts to the PC's internet connection in two steps:
// 1. DNS: if the PC's DNS returns a false address for a blocked site, Windows is switched to Cloudflare DNS (over HTTPS
//    on Windows 11, plain on Windows 10). dns.ps1 then checks again. If the answer is still false, it runs
//    dnscrypt-proxy, a local DNS-over-HTTPS server, and checks once more. The old DNS is saved and restored on uninstall.
// 2. Strategy: the known Turkish strategies for winws and winws2, then general ones, are tested against the blocked
//    site. The provider, found by its AS number, sets the order, so its known strategies win ties. If none works, the
//    service gets the provider's first strategy and the app says so.
// Both steps run inside install's elevated .cmd, because winws and DNS changes need admin. This file writes the .cmd
// lines and reads the logs they leave (probe.txt, strategy.txt).
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Larp {
  static class Adapt {
    const string Host = "discord.com";  // blocked by DPI and by DNS in Turkey
    const string Prefix = "--wf-tcp=80,443 --wf-udp=443,50000,50100";
    static readonly string[] Strategies = {
      "--dpi-desync=multidisorder --dpi-desync-split-pos=2 --dpi-desync-split-seqovl=1",       // TT, SuperOnline, Kablonet, Turkcell, Vodafone mobile (winws2 presets)
      "--dpi-desync=fake --dpi-desync-fooling=md5sig",                                         // SuperOnline
      "--dpi-desync=fake --dpi-desync-ttl=4",                                                  // Türk Telekom, Kablonet
      "--dpi-desync=fake --dpi-desync-ttl=3",                                                  // Türk Telekom (2)
      "--dpi-desync=fake --dpi-desync-fooling=md5sig --dpi-desync-ttl=3",                      // SuperOnline (2)
      "--dpi-desync=fake --dpi-desync-ttl=5",                                                  // Telekom Mobil
      "--dpi-desync=fake,multisplit --dpi-desync-ttl=5 --dpi-desync-split-pos=2",              // Vodafone (winws2 preset)
      "--dpi-desync=fake,multisplit --dpi-desync-fooling=badseq --dpi-desync-split-pos=1,midsld",  // Vodafone
      "--dpi-desync=fake --dpi-desync-fake-tls=0x00000000 --dpi-desync-ttl=5",                 // Telekom Mobil (winws2 preset)
      "--dpi-desync=fake --dpi-desync-ttl=1 --dpi-desync-autottl=3",                           // Turkcell hotspot
      "--dpi-desync=multisplit --dpi-desync-split-pos=2",                                      // Vodafone hotspot
      "--dpi-desync=multidisorder --dpi-desync-split-pos=1,midsld",
      "--dpi-desync=fake,multidisorder --dpi-desync-fooling=badseq --dpi-desync-split-pos=1,midsld",
      "--dpi-desync=fakeddisorder --dpi-desync-fooling=badseq --dpi-desync-split-pos=midsld",
      "--dpi-desync=hostfakesplit --dpi-desync-fooling=badseq",
    };

    // Turkish providers by AS number, with the strategies their presets name, best first. (Vodafone's mobile network is
    // AS15897; its fixed one, once Borusan and Koçnet, is AS15924 and AS8386. TurkNet is blocked by DNS only.)
    static readonly Dictionary<int, (string Name, int[] Order)> Providers = new Dictionary<int, (string, int[])> {
      [9121] = ("Turk Telekom", new[] { 0, 2, 3 }),
      [34984] = ("Superonline", new[] { 0, 1, 4 }),
      [47524] = ("Turksat Kablonet", new[] { 0, 2 }),
      [15924] = ("Vodafone Net", new[] { 6, 7 }),
      [8386] = ("Vodafone Net", new[] { 6, 7 }),
      [20978] = ("Telekom Mobil", new[] { 8, 5 }),
      [16135] = ("Turkcell Mobil", new[] { 0, 9 }),
      [15897] = ("Vodafone Mobil", new[] { 0, 10 }),
      [12735] = ("TurkNet", new int[0]),
    };

    // the order the strategies are tried in: the provider's first, then the rest as listed
    static int[] Order(int? asn) {
      var first = asn != null && Providers.TryGetValue(asn.Value, out var p) ? p.Order : new int[0];
      return first.Concat(Enumerable.Range(0, Strategies.Length).Except(first)).ToArray();
    }

    // a DNS question asked over HTTPS (Cloudflare, then Google), so the provider cannot change the answer: the records
    // of the type (1 = A, 16 = TXT)
    static List<string> Doh(string name, int type) {
      foreach (var url in new[] { $"https://1.1.1.1/dns-query?name={name}&type={type}", $"https://8.8.8.8/resolve?name={name}&type={type}" }) {
        try {
          var json = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(Get(url, "application/dns-json"));
          var answers = (json.TryGetValue("Answer", out var answer) ? (ArrayList)answer : new ArrayList())
            .Cast<Dictionary<string, object>>()
            .Where(a => Convert.ToInt32(a["type"]) == type)
            .Select(a => (string)a["data"]).ToList();
          if (answers.Count > 0) return answers;
        } catch (Exception) { }
      }
      return new List<string>();
    }

    static string Get(string url, string accept) {
      var req = (HttpWebRequest)WebRequest.Create(url);
      req.Accept = accept;
      req.Timeout = req.ReadWriteTimeout = 5000;
      using (var res = req.GetResponse())
      using (var body = new StreamReader(res.GetResponseStream())) return body.ReadToEnd();
    }

    // this PC's provider: its public address (as Cloudflare sees it), then that address's AS number from Team Cymru's
    // DNS ("34984 | 217.131.64.0/21 | TR | ..."). null when either is not found.
    static int? Asn() {
      try {
        var ip = Get("https://1.1.1.1/cdn-cgi/trace", "text/plain").Split('\n').FirstOrDefault(l => l.StartsWith("ip="))?.Substring(3).Trim();
        if (!IPAddress.TryParse(ip ?? "", out var addr) || addr.AddressFamily != AddressFamily.InterNetwork) return null;
        var txt = Doh(string.Join(".", ip.Split('.').Reverse()) + ".origin.asn.cymru.com", 16).FirstOrDefault();
        return int.TryParse(txt?.Trim('"', ' ').Split(' ', '|').FirstOrDefault(), out var asn) ? asn : (int?)null;
      } catch (Exception) {
        return null;
      }
    }

    // what this PC's DNS answers (as every app sees it)
    static List<string> PcIps(string name) {
      try {
        return Dns.GetHostAddresses(name).Where(a => a.AddressFamily == AddressFamily.InterNetwork).Select(a => a.ToString()).ToList();
      } catch (Exception) {
        return new List<string>();
      }
    }

    // dns.ps1, run as admin: "set" saves the DNS of each connected or physical adapter and points it at Cloudflare (over
    // HTTPS where Windows has it; how Windows had those Cloudflare addresses is saved first), then checks the site
    // against "expect"; when the answer is still false it runs
    // dnscrypt-proxy (the service larp-dns, from the "dnscrypt" folder) and points the adapters at it. It prints
    // "dns ok", "dns ok proxy" or "dns lies". "reset" puts the saved DNS back (DHCP where it was DHCP) and removes
    // larp-dns; "purge" also puts the Cloudflare DNS-over-HTTPS entries back as they were.
    public static IEnumerable<string> DnsLines(string appDir, string mode, string expect = "") {
      string ps1 = Path.Combine(appDir, "dns.ps1"), backup = Path.Combine(appDir, "dns-backup.json"), proxy = Path.Combine(appDir, "dnscrypt");
      Directory.CreateDirectory(appDir);
      File.WriteAllBytes(ps1, Program.Bytes("dns.ps1"));
      var line = $"powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{ps1}\" {mode} \"{backup}\"";
      if (mode != "set") return new[] { $"if exist \"{backup}\" {line}", $"if exist \"{proxy}\" rmdir /s /q \"{proxy}\"" };
      Directory.CreateDirectory(proxy);
      foreach (var f in new[] { "dnscrypt-proxy.exe", "dnscrypt-proxy.toml" }) {
        var to = Path.Combine(proxy, f);
        var bytes = Program.Bytes(f);
        if (!File.Exists(to) || !File.ReadAllBytes(to).SequenceEqual(bytes)) File.WriteAllBytes(to, bytes);  // (it may be running)
      }
      return new[] { $"{line} {Host} {expect} \"{proxy}\" >>\"{Path.Combine(appDir, "probe.txt")}\"" };
    }

    public static bool DnsChanged(string appDir) => File.Exists(Path.Combine(appDir, "dns-backup.json"));

    public const string DnsService = "larp-dns";

    // warp.ps1, run as admin, with WireGuard's installer beside it: "set" makes the WARP tunnel and prints
    // "warp <http code>" (the site through it), "warp no-wireguard" or "warp no-account"; "remove" removes the tunnel,
    // and WireGuard if "set" installed it
    public const string WarpTunnel = "larp-warp";
    public const string WarpService = "WireGuardTunnel$" + WarpTunnel;

    // true when install put WireGuard on this PC (warp.ps1 leaves this mark), so uninstall removes it
    public static bool WireGuardAdded(string appDir) => File.Exists(Path.Combine(appDir, "warp", "installed-wireguard"));

    public static string WarpLine(string appDir, string mode, string ip = "") {
      var dir = Path.Combine(appDir, "warp");
      Directory.CreateDirectory(dir);
      foreach (var f in new[] { "warp.ps1", "wireguard-amd64-1.1.1.msi" }) File.WriteAllBytes(Path.Combine(dir, f), Program.Bytes(f));
      var line = $"powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{Path.Combine(dir, "warp.ps1")}\" {mode} \"{dir}\"";
      return mode == "set" ? $"{line} {Host} {ip} >>\"{Path.Combine(appDir, "probe.txt")}\"" : line;
    }

    // true when install chose WARP: the switch then turns the tunnel on and off, not the larp service
    public static bool UsesWarp(string appDir) {
      try {
        return File.ReadAllLines(Path.Combine(appDir, "strategy.txt")).FirstOrDefault()?.Trim() == "warp";
      } catch (IOException) {
        return false;
      }
    }

    // the install .cmd lines that pick the strategy and create the service with it. "create(args)" gives the sc create
    // lines for one argument string. All strategies are tried at once, in one round: one winws runs every strategy, each
    // for its own address of the site (Cloudflare serves it on every address of its block), and one curl per address
    // asks at the same time. Of those that get through, the provider's likeliest wins. probe.txt gets one line per step:
    // "isp <AS number> <name>", "ip <address>", "dns ok|lies", "none <http code>" (no strategy), "winws bad" (it refused
    // the arguments) or "winws exited" (it stopped at once, as when its driver cannot load), then, in the provider's
    // order, "<i> <http code>". When none gets through, WARP is tried (warp.ps1), which adds "warp ...". strategy.txt
    // gets the chosen number, "warp" or "none". (The larp service is made in every case, with the provider's best
    // strategy when none got through.)
    public static List<string> Plan(string appDir, string exe, Func<string, IEnumerable<string>> create) {
      var pcTask = Task.Run(() => PcIps(Host));
      var asnTask = Task.Run(Asn);
      var real = Doh(Host, 1);
      var pc = pcTask.Result;
      var asn = asnTask.Result;
      var order = Order(asn);
      string log = Path.Combine(appDir, "probe.txt"), chosen = Path.Combine(appDir, "strategy.txt");
      var isp = asn != null && Providers.TryGetValue(asn.Value, out var p) ? p.Name : "unknown";
      // (">file echo 0": "echo 0>file" would read the 0 as a handle number)
      var ip = real.Concat(pc).FirstOrDefault();
      var lines = new List<string> { $">\"{log}\" echo isp {asn?.ToString() ?? "none"} {isp}", $">>\"{log}\" echo ip {ip ?? "none"}" };
      // the provider's DNS lies about the site: Cloudflare's
      if (real.Count > 0 && !pc.Any(real.Contains)) lines.AddRange(DnsLines(appDir, "set", string.Join(",", real)));
      IEnumerable<string> Choose(int i, string mark) =>
        create($"{Prefix} {Strategies[i]}").Concat(new[] { $">\"{chosen}\" echo {mark}", "goto made" });
      if (ip == null) {  // offline: nothing to test against
        lines.AddRange(Choose(order[0], "none"));
        lines.Add(":made");
        return lines;
      }
      string Ask(string address) =>
        $"curl.exe -s -o NUL -m 6 --ssl-no-revoke --resolve {Host}:443:{address} -w \"%%{{http_code}}\" https://{Host}/";
      lines.Add("set CODE=000");
      lines.Add($"for /f %%c in ('{Ask(ip)}') do set CODE=%%c");
      lines.Add($">>\"{log}\" echo none %CODE%");
      var at = Addresses(ip, Strategies.Length);
      var all = Prefix + " " + string.Join(" --new ", Strategies.Select((st, i) => $"--ipset-ip={at[i]} {st}"));
      lines.Add($"\"{exe}\" --dry-run {all} >nul 2>&1 || (>>\"{log}\" echo winws bad & goto none)");
      lines.Add($"start \"\" /b \"{exe}\" {all}");
      lines.Add("ping -n 3 127.0.0.1 >nul");
      lines.Add($"tasklist /fi \"imagename eq winws.exe\" /nh | find /i \"winws.exe\" >nul || (>>\"{log}\" echo winws exited & goto none)");
      string Answer(int i) => Path.Combine(appDir, $"code{i}.txt");
      for (var i = 0; i < Strategies.Length; i++) lines.Add($"start \"\" /b {Ask(at[i])} >\"{Answer(i)}\"");
      lines.Add("ping -n 8 127.0.0.1 >nul");
      lines.Add("taskkill /f /im winws.exe >nul 2>&1");
      lines.Add("taskkill /f /im curl.exe >nul 2>&1");
      foreach (var i in order) {
        lines.Add($"set C{i}=000");
        lines.Add($"set /p C{i}=<\"{Answer(i)}\"");
        lines.Add($">>\"{log}\" echo {i} %C{i}%");
        lines.Add($"del /f /q \"{Answer(i)}\" >nul 2>&1");
      }
      foreach (var i in order) lines.Add($"if not \"%C{i}%\"==\"000\" goto s{i}");
      lines.Add(":none");
      lines.Add(WarpLine(appDir, "set", ip));
      lines.Add($"findstr /r /x /c:\"warp [1-9][0-9][0-9]\" \"{log}\" >nul && goto warp");
      lines.AddRange(Choose(order[0], "none"));  // nothing got through: the provider's best
      lines.Add(":warp");
      lines.AddRange(Choose(order[0], "warp"));
      for (var i = 0; i < Strategies.Length; i++) {
        lines.Add($":s{i}");
        lines.AddRange(Choose(i, i.ToString()));
      }
      lines.Add(":made");
      return lines;
    }

    // n addresses of the site's /24 block, from the one DNS gave on (Cloudflare answers for the site on each of them)
    static string[] Addresses(string ip, int n) {
      var b = ip.Split('.').Select(int.Parse).ToArray();
      return Enumerable.Range(0, n).Select(k => $"{b[0]}.{b[1]}.{b[2]}.{(b[3] - 1 + k) % 254 + 1}").ToArray();
    }

    // what install found, from the log the .cmd left: null when a strategy got through and the DNS (if changed) is right,
    // else what is wrong, for the person
    public static string Problem(string appDir) {
      string[] log, chosen;
      try {
        log = File.ReadAllLines(Path.Combine(appDir, "probe.txt"));
        chosen = File.ReadAllLines(Path.Combine(appDir, "strategy.txt"));
      } catch (IOException) {
        return "install did not finish";
      }
      var mark = chosen.FirstOrDefault()?.Trim();
      if (mark == "warp") return "no strategy got through here, so the switch turns on Cloudflare WARP (a VPN) instead.";
      if (mark != "none") {
        return log.Any(l => l.Trim() == "dns lies") ? $"larp is installed, but the DNS still gives a false address for {Host}." : null;
      }
      if (log.Any(l => l.Trim() == "ip none")) return "larp is installed, but this PC was offline, so nothing was tested.";
      if (log.Any(l => l.Trim() == "winws bad" || l.Trim() == "winws exited")) {
        return "larp is installed, but winws could not run here. an antivirus or Smart App Control may block it.";
      }
      return $"larp is installed, but no strategy got through to {Host} on this internet.";
    }
  }
}
