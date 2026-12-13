// "delete everything" also removes what came with the download: copies of larp.exe, a .zip that holds larp.exe, the
// release's SHA256SUMS.txt and licenses.zip (or the folder it was unzipped to), and then the folder larp.exe ran from.
// It looks in larp.exe's folder, the folder above it, Downloads and the desktop, and one folder deep in each. A file
// goes only when it is larp's: an exe whose version info says larp, a zip with nothing in it but larp's files, a sums
// file with this exe's hash. A folder goes only once it is empty, and never one of Windows' own folders.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows.Forms;

namespace Larp {
  static class Download {
    static readonly string Self = Application.ExecutablePath;
    static readonly string SelfDir = Path.GetDirectoryName(Self);
    static readonly Lazy<string> SelfHash = new Lazy<string>(() => Hash(File.ReadAllBytes(Self)));

    // the files in a release beside larp.exe (licenses.zip is checked by its contents)
    static readonly string[] ReleaseFiles = { "larp.exe", "SHA256SUMS.txt", "licenses.zip", "LICENSE", "README.md" };

    static string Hash(byte[] bytes) {
      using (var sha = SHA256.Create()) return string.Concat(sha.ComputeHash(bytes).Select(b => b.ToString("x2")));
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out string path);
    static readonly Guid DownloadsId = new Guid("374DE290-123F-4565-9164-39C4925E467B");

    static string Downloads() {
      try {
        if (SHGetKnownFolderPath(DownloadsId, 0, IntPtr.Zero, out var path) == 0) return path;
      } catch (Exception) { }
      return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    static string Norm(string dir) => Path.GetFullPath(dir).TrimEnd('\\');

    // Windows' own folders (the desktop, Downloads, Documents, the user folder, Program Files and so on) and drive roots:
    // these stay even when empty
    static HashSet<string> Kept() {
      var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Norm(Downloads()) };
      foreach (Environment.SpecialFolder f in Enum.GetValues(typeof(Environment.SpecialFolder))) {
        var path = Environment.GetFolderPath(f);
        if (path != "") kept.Add(Norm(path));
      }
      foreach (var drive in DriveInfo.GetDrives()) kept.Add(Norm(drive.Name));
      return kept;
    }

    static bool IsLarpExe(string path) {
      try {
        var info = FileVersionInfo.GetVersionInfo(path);
        return info.ProductName == "larp" && string.Equals(info.OriginalFilename, "larp.exe", StringComparison.OrdinalIgnoreCase);
      } catch (Exception) {
        return false;
      }
    }

    // a license file of the release: LICENSE, THIRD_PARTY_NOTICES.md or "<part>-<license>.txt". A set of them is
    // larp's when winws's license is in it.
    static bool IsLicense(string name) =>
      name == "LICENSE" || name == "THIRD_PARTY_NOTICES.md" || (name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) && name.Contains("-"));

    static bool IsLicenses(IList<string> names) =>
      names.Count > 0 && names.Contains("THIRD_PARTY_NOTICES.md") && names.Contains("winws-MIT.txt") && names.All(IsLicense);

    // a zip of larp's: it holds a larp.exe, or it is licenses.zip, and everything else in it is a file of the release
    static bool IsLarpZip(string path) {
      try {
        using (var zip = ZipFile.OpenRead(path)) {
          var files = zip.Entries.Where(e => e.Name != "").ToList();  // (folders have no name)
          var names = files.Select(e => e.Name).ToList();
          if (IsLicenses(names)) return true;
          var exes = files.Where(e => e.Name.Equals("larp.exe", StringComparison.OrdinalIgnoreCase)).ToList();
          if (exes.Count == 0 || !files.All(e => ReleaseFiles.Contains(e.Name, StringComparer.OrdinalIgnoreCase)
              || e.FullName.StartsWith("licenses/", StringComparison.OrdinalIgnoreCase) && IsLicense(e.Name))) return false;
          // (its larp.exe must be larp's: unzipped to a temporary file to read its version info)
          var temp = Path.GetTempFileName();
          try {
            exes[0].ExtractToFile(temp, true);
            return IsLarpExe(temp);
          } finally {
            File.Delete(temp);
          }
        }
      } catch (Exception) {
        return false;
      }
    }

    static bool IsSums(string path) {
      try {
        return new FileInfo(path).Length < 4096 && File.ReadAllText(path).IndexOf(SelfHash.Value, StringComparison.OrdinalIgnoreCase) >= 0;
      } catch (Exception) {
        return false;
      }
    }

    // a browser names a second download "SHA256SUMS (1).txt": the name up to a space or a bracket
    static string Stem(string path) {
      var name = Path.GetFileNameWithoutExtension(path);
      var cut = name.IndexOfAny(new[] { ' ', '(' });
      return cut < 0 ? name : name.Substring(0, cut);
    }

    static bool IsLarps(string path) {
      if (string.Equals(path, Self, StringComparison.OrdinalIgnoreCase)) return false;  // (this exe goes after it exits)
      switch (Path.GetExtension(path).ToLowerInvariant()) {
        case ".exe": return IsLarpExe(path);
        case ".zip": return IsLarpZip(path);
        case ".txt": return Stem(path).Equals("SHA256SUMS", StringComparison.OrdinalIgnoreCase) && IsSums(path);
        default: return false;
      }
    }

    // licenses.zip unzipped: a folder with only the license files
    static bool IsLicensesFolder(string dir) {
      try {
        return Directory.GetDirectories(dir).Length == 0 && IsLicenses(Directory.GetFiles(dir).Select(Path.GetFileName).ToList());
      } catch (Exception) {
        return false;
      }
    }

    static bool TryDelete(string path) {
      try {
        File.SetAttributes(path, FileAttributes.Normal);
        File.Delete(path);
        return true;
      } catch (Exception) {
        return false;
      }
    }

    // larp's files in the folder, and (when depth is 1) in the folders in it; a folder in it that this empties goes too.
    // true when something was deleted.
    static bool Clean(string dir, int depth, HashSet<string> kept) {
      var any = false;
      string[] files, dirs;
      try {
        files = Directory.GetFiles(dir);
        dirs = depth > 0 ? Directory.GetDirectories(dir) : new string[0];
      } catch (Exception) {
        return false;
      }
      foreach (var f in files) if (IsLarps(f) && TryDelete(f)) any = true;
      foreach (var d in dirs) {
        if (kept.Contains(Norm(d)) || Norm(d).Equals(Norm(SelfDir), StringComparison.OrdinalIgnoreCase)) continue;
        if (IsLicensesFolder(d)) {
          foreach (var f in Directory.GetFiles(d)) TryDelete(f);
        } else if (!Clean(d, depth - 1, kept)) {
          continue;
        }
        any = true;
        try { Directory.Delete(d, false); } catch (Exception) { }  // (only when empty)
      }
      return any;
    }

    // deletes larp's downloaded files now, all but this exe. Returns the folders to remove once this exe is gone, if
    // they are empty then: its own folder, and the one above it when its name says larp.
    public static List<string> Clean() {
      var kept = Kept();
      var parent = Path.GetDirectoryName(SelfDir);
      var dirs = new[] { SelfDir, parent, Downloads(), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) }
        .Where(d => !string.IsNullOrEmpty(d) && Directory.Exists(d)).Select(Norm).Distinct(StringComparer.OrdinalIgnoreCase);
      foreach (var d in dirs) Clean(d, 1, kept);
      var later = new List<string>();
      if (!kept.Contains(Norm(SelfDir))) {
        later.Add(SelfDir);
        if (parent != null && !kept.Contains(Norm(parent)) && Path.GetFileName(parent).IndexOf("larp", StringComparison.OrdinalIgnoreCase) >= 0) {
          later.Add(parent);
        }
      }
      return later;
    }
  }
}
