// Downloads the programs packed into larp.exe from their official sources at fixed versions. It stops if a file does
// not match the SHA256SUMS in its folder:
//   winws/         winws and WinDivert, from the official Windows bundle at a fixed commit
//   dnscrypt/      dnscrypt-proxy.exe, from the DNSCrypt/dnscrypt-proxy release zip (DNS over HTTPS on Windows 10)
//   wireguard/     the WireGuard for Windows installer, from download.wireguard.com (the WARP fallback)
// The files are not kept in git. Every build, local or on GitHub Actions, fetches them here, so anyone can check their
// source. To update a part, change its URL, run with --update to rewrite SHA256SUMS, and review the change.
const { execFileSync } = require("child_process");
const crypto = require("crypto");
const fs = require("fs");
const os = require("os");
const path = require("path");

const WINWS = "https://raw.githubusercontent.com/bol-van/zapret-win-bundle/caf11b2d799325453e7eb9faa7217f771a268bfb/zapret-winws";
const DNSCRYPT = "https://github.com/DNSCrypt/dnscrypt-proxy/releases/download/2.1.21/dnscrypt-proxy-win64-2.1.21.zip";
// each file: where it comes from, and, for a file inside a zip, its path there
const PARTS = {
  "winws": Object.fromEntries(["cygwin1.dll", "WinDivert.dll", "WinDivert64.sys", "winws.exe"].map((f) => [f, { url: `${WINWS}/${f}` }])),
  dnscrypt: {
    "dnscrypt-proxy.exe": { url: DNSCRYPT, entry: "win64/dnscrypt-proxy.exe" },
    LICENSE: { url: DNSCRYPT, entry: "win64/LICENSE" },
  },
  wireguard: { "wireguard-amd64-1.1.1.msi": { url: "https://download.wireguard.com/windows-client/wireguard-amd64-1.1.1.msi" } },
};
const update = process.argv.includes("--update");
const sha256 = (data) => crypto.createHash("sha256").update(data).digest("hex");

const downloads = new Map();
async function download(url) {
  if (!downloads.has(url)) {
    downloads.set(url, fetch(url).then(async (res) => {
      if (!res.ok) throw new Error(`${url}: HTTP ${res.status}`);
      return Buffer.from(await res.arrayBuffer());
    }));
  }
  return downloads.get(url);
}

// a file inside a zip, through the tar of Windows (its bsdtar reads zip; a GNU tar first on PATH does not)
function unzip(data, entry) {
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), "larp-part-"));
  try {
    fs.writeFileSync(path.join(tmp, "part.zip"), data);
    execFileSync(path.join(process.env.SystemRoot, "System32", "tar.exe"), ["-xf", "part.zip", entry], { cwd: tmp });
    return fs.readFileSync(path.join(tmp, entry));
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
}

(async () => {
  for (const [folder, files] of Object.entries(PARTS)) {
    const dir = path.join(__dirname, "..", folder), sums = path.join(dir, "SHA256SUMS");
    fs.mkdirSync(dir, { recursive: true });
    const expected = new Map(fs.existsSync(sums) ? fs.readFileSync(sums, "utf8").trim().split(/\r?\n/).map((l) => l.trim().split(/\s+/).reverse()) : []);
    const lines = [];
    for (const [name, from] of Object.entries(files)) {
      const raw = await download(from.url);
      const data = from.entry ? unzip(raw, from.entry) : raw;
      const hash = sha256(data);
      if (!update && hash !== expected.get(name)) throw new Error(`${folder}/${name}: SHA256 ${hash} does not match SHA256SUMS`);
      fs.writeFileSync(path.join(dir, name), data);
      lines.push(`${hash}  ${name}`);
      console.log(`${folder}/${name}  ${hash}  ok`);
    }
    if (update) fs.writeFileSync(sums, lines.join("\n") + "\n");
  }
})().catch((err) => { console.error(err.message); process.exit(1); });
