using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace Iris {
    // Read-only launcher metadata. The foreground executable always supplies the
    // PID and creation time used for capture. Catalog entries never start programs.
    internal sealed class InstalledGameCatalog {
        sealed class Entry {
            internal string Root, Executable, Name, RecompMarker;
            internal string[] ProcessNames;
        }

        readonly string recompDirectory, epicDirectory;
        readonly Func<int, string, DateTime, bool> recompOwner;
        readonly List<Entry> entries = new List<Entry>();
        readonly Dictionary<string,string> standalone = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        readonly object gate = new object();
        DateTime nextRefresh;
        static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

        internal InstalledGameCatalog(string roaming, string programData, Func<int, string, DateTime, bool> recompOwner = null) {
            recompDirectory = Path.Combine(roaming, "com.recomplauncher.app");
            epicDirectory = Path.Combine(programData, "Epic", "EpicGamesLauncher", "Data", "Manifests");
            this.recompOwner = recompOwner ?? IsLiveRecompLauncher;
        }

        internal string Match(string executable) {
            string path = LocalPath(executable);
            if (path == null || !GameProcessDiscovery.Suggestible(path) || IsUtility(path))
                return null;
            string name = Path.GetFileName(path);
            lock (gate) {
                if (DateTime.UtcNow >= nextRefresh) {
                    Reload();
                    standalone.Clear();
                    nextRefresh = DateTime.UtcNow.AddSeconds(15);
                }
                var exact = entries.FirstOrDefault(entry => Paths.Equals(path, entry.Executable));
                if (exact != null) return exact.Name;
                foreach (var entry in entries) {
                    if (!Below(path, entry.Root))
                        continue;
                    if (entry.ProcessNames != null && entry.ProcessNames.Contains(name, Paths))
                        return entry.Name;
                    if (entry.RecompMarker != null && HasLiveRecompMarker(entry.RecompMarker, executable))
                        return entry.Name;
                }
                string match;
                if (standalone.TryGetValue(path, out match)) return match;
                string unreal = UnrealProject(path);
                var epicGame = unreal == null ? null : entries.FirstOrDefault(entry =>
                    entry.ProcessNames != null && Below(path, entry.Root));
                match = epicGame != null ? epicGame.Name : unreal ?? MatchStandalone(path);
                if (standalone.Count < 128) standalone[path] = match;
                return match;
            }
        }

        void Reload() {
            entries.Clear();
            var library = ReadObject(Path.Combine(recompDirectory, "library.json"), 16 * 1024 * 1024);
            var installed = Field(library, "installed") as Dictionary<string, object>;
            if (installed != null) {
                foreach (var pair in installed.Take(4096)) {
                    var game = pair.Value as Dictionary<string, object>;
                    string root = LocalPath(Field(game, "path") as string);
                    if (!GameDirectory(root)) continue;
                    entries.Add(new Entry {
                        Root = root,
                        Executable = ChildExecutable(root, Field(game, "exe") as string),
                        Name = Title(Field(game, "name"), root),
                        RecompMarker = MarkerName(Field(game, "id") as string ?? pair.Key)
                    });
                }
            }
            foreach (string manifest in ListFiles(epicDirectory, "*.item", 4096)) {
                var game = ReadObject(manifest, 512 * 1024);
                var categories = Strings(Field(game, "AppCategories"));
                if (!categories.Contains("games", Paths) || object.Equals(Field(game, "bIsIncompleteInstall"), true)
                    || object.Equals(Field(game, "bIsExecutable"), false))
                    continue;
                string root = LocalPath(Field(game, "InstallLocation") as string);
                if (!GameDirectory(root)) continue;
                string main = Field(game, "MainWindowProcessName") as string;
                var processes = Strings(Field(game, "ProcessNames")).Concat(new[] { main });
                entries.Add(new Entry {
                    Root = root,
                    Executable = ChildExecutable(root, Field(game, "LaunchExecutable") as string),
                    Name = Title(Field(game, "DisplayName"), root),
                    ProcessNames = processes.Where(p => !string.IsNullOrWhiteSpace(p))
                        .Select(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? p : p + ".exe")
                        .Where(IsExecutableName).ToArray()
                });
            }
        }

        static string MatchStandalone(string executable) {
            string directory = Path.GetDirectoryName(executable);
            string name = Path.GetFileNameWithoutExtension(executable);
            string data = Path.Combine(directory, name + "_Data");
            if (File.Exists(Path.Combine(directory, "UnityPlayer.dll")) && File.Exists(Path.Combine(data, "globalgamemanagers")))
                return name;

            var folder = new DirectoryInfo(directory);
            for (int depth = 0; folder != null && folder.Parent != null && depth < 6; depth++, folder = folder.Parent) {
                foreach (string manifest in ListFiles(folder.FullName, "goggame-*.info", 32)) {
                    var game = ReadObject(manifest, 256 * 1024);
                    foreach (var item in Items(Field(game, "playTasks"))) {
                        var task = item as Dictionary<string, object>;
                        if (object.Equals(Field(task, "isPrimary"), true)
                            && Paths.Equals(executable, ChildExecutable(folder.FullName, Field(task, "path") as string)))
                            return Title(Field(game, "name"), folder.FullName);
                    }
                }
            }
            return null;
        }

        static string UnrealProject(string executable) {
            var folder = new DirectoryInfo(Path.GetDirectoryName(executable));
            if (Path.GetFileNameWithoutExtension(executable).EndsWith("-Win64-Shipping", StringComparison.OrdinalIgnoreCase)
                && Paths.Equals(folder.Name, "Win64") && folder.Parent != null
                && Paths.Equals(folder.Parent.Name, "Binaries") && folder.Parent.Parent != null) {
                var project = folder.Parent.Parent;
                if (ListFiles(Path.Combine(project.FullName, "Content", "Paks"), "*.pak", 1).Length != 0
                    || ListFiles(Path.Combine(project.FullName, "Content", "Paks"), "*.utoc", 1).Length != 0)
                    return project.Name;
            }
            return null;
        }

        bool HasLiveRecompMarker(string marker, string executable) {
            try {
                var file = new FileInfo(Path.Combine(recompDirectory, "playing", marker));
                if (!file.Exists || file.Length > 16) return false;
                DateTime modified = file.LastWriteTimeUtc;
                double age = (DateTime.UtcNow - modified).TotalSeconds;
                if (age < -2 || age > 60) return false;
                int pid;
                return int.TryParse(File.ReadAllText(file.FullName).Trim(), out pid) && pid > 0
                    && recompOwner(pid, executable, modified);
            } catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        static bool IsLiveRecompLauncher(int pid, string executable, DateTime modified) {
            string path;
            long started;
            return GameProcessDiscovery.Identity(pid, out path, out started) && started <= modified.Ticks
                && IsRecompLauncher(Path.GetFileNameWithoutExtension(path)) && !Paths.Equals(path, executable);
        }

        static string MarkerName(string id) {
            if (string.IsNullOrWhiteSpace(id) || id.Length > 160) return null;
            string safe = new string(id.Select(c => c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z'
                || c >= '0' && c <= '9' || c == '-' || c == '_' ? c : '-').ToArray());
            return safe.All(c => c == '-') ? "game" : safe;
        }

        static bool IsRecompLauncher(string name) {
            return Paths.Equals(name, "recomplauncher") || Paths.Equals(name, "recomp-launcher") || Paths.Equals(name, "Recomp Launcher");
        }

        internal static bool IsUtility(string path) {
            string name = Path.GetFileNameWithoutExtension(path);
            return IsRecompLauncher(name) || new[] {
                "EpicGamesLauncher", "EpicWebHelper", "GalaxyClient", "GOG Galaxy", "Battle.net", "Agent",
                "EADesktop", "EALauncher", "UbisoftConnect", "upc", "RiotClientServices", "RiotClientUx",
                "Unity", "UnityHub", "UnrealEditor", "Godot", "Launcher", "setup", "uninstall",
                "CrashReportClient", "UnityCrashHandler64", "bootstrapper", "FortniteBootstrapper", "FortniteLauncher",
                "EasyAntiCheat", "EasyAntiCheat_EOS", "BEService", "Microsoft.Photos", "Video.UI",
                "Spotify", "opera", "brave", "vivaldi", "msedgewebview2", "obs32", "msiexec"
            }.Contains(name, Paths);
        }

        static bool IsExecutableName(string name) {
            return !string.IsNullOrWhiteSpace(name) && name.IndexOfAny(new[] { '\\', '/', ':' }) < 0
                && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        }

        static string ChildExecutable(string directory, string candidate) {
            if (string.IsNullOrWhiteSpace(candidate)) return null;
            try {
                string path = LocalPath(Path.IsPathRooted(candidate) ? candidate : Path.Combine(directory, candidate));
                return path != null && Below(path, directory) && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? path : null;
            } catch (ArgumentException) { return null; }
        }

        static string LocalPath(string value) {
            if (string.IsNullOrWhiteSpace(value) || value.Length < 3 || value[1] != ':' || (value[2] != '\\' && value[2] != '/'))
                return null;
            try { return Path.GetFullPath(value); }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (IOException) { return null; }
        }

        static bool GameDirectory(string directory) {
            return directory != null && !Paths.Equals(directory, Path.GetPathRoot(directory));
        }

        static bool Below(string path, string directory) {
            return path.StartsWith(directory.TrimEnd('\\', '/') + "\\", StringComparison.OrdinalIgnoreCase);
        }

        static string Title(object value, string directory) {
            string title = value as string;
            if (string.IsNullOrWhiteSpace(title)) return Path.GetFileName(directory.TrimEnd('\\', '/'));
            return title.Substring(0, Math.Min(120, title.Length));
        }

        static object Field(Dictionary<string, object> data, string key) {
            object value;
            return data != null && data.TryGetValue(key, out value) ? value : null;
        }

        static object[] Items(object value) { return value as object[] ?? new object[0]; }
        static IEnumerable<string> Strings(object value) { return Items(value).OfType<string>(); }

        static string[] ListFiles(string directory, string pattern, int limit) {
            try { return Directory.EnumerateFiles(directory, pattern).Take(limit).ToArray(); }
            catch (IOException) { return new string[0]; }
            catch (UnauthorizedAccessException) { return new string[0]; }
        }

        static Dictionary<string, object> ReadObject(string path, int limit) {
            try {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                    if (stream.Length > limit) return null;
                    using (var reader = new StreamReader(stream)) {
                        char[] buffer = new char[limit + 1];
                        int length = reader.ReadBlock(buffer, 0, buffer.Length);
                        if (length > limit) return null;
                        return new JavaScriptSerializer { MaxJsonLength = limit, RecursionLimit = 48 }
                            .DeserializeObject(new string(buffer, 0, length)) as Dictionary<string, object>;
                    }
                }
            } catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
        }
    }
}
