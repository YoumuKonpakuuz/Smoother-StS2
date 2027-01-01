using System;
using System.IO;
using System.Collections.Generic;
using System.Text;
using MegaCrit.Sts2.Core.Modding;

namespace Sts2PerfCompatFix {
    // Resolve only on the main thread. The game supplies the account and owns
    // path validation, link checks and atomic replacement. Older builds may
    // have no ModStorage type at all, so keep it out of field/method signatures.
    internal sealed class ModFiles {
        internal static ModFiles Current { get; private set; }
        internal static bool HasGameApi { get; private set; }
        internal const string Methods = "smoother-jit-v1.cache";
        internal const string Resources = "resource-usage-v1.json";
        internal const string Preferences = "legacy-subprefs.json";
        private readonly Func<string,byte[]> _read;
        private readonly Func<string,byte[],bool> _write;
        private readonly Func<string,bool> _exists;
        private readonly Func<string,bool> _shippedExists;
        private readonly Func<string,string> _shippedText;
        private readonly Func<string,string,bool> _append;
        private readonly Func<string,IReadOnlyList<string>> _list;
        private readonly Func<string,bool> _delete;

        internal bool CanLog { get { return _append != null; } }

        internal ModFiles(object storage) {
            _read = Bind<Func<string,byte[]>>(storage,"ReadBytes",typeof(string));
            _write = Bind<Func<string,byte[],bool>>(storage,"WriteBytes",typeof(string),typeof(byte[]));
            _exists = Bind<Func<string,bool>>(storage,"Exists",typeof(string));
            _shippedExists = Bind<Func<string,bool>>(storage,"ModFolderFileExists",typeof(string));
            _shippedText = Bind<Func<string,string>>(storage,"ReadModFolderText",typeof(string));
            _append = Bind<Func<string,string,bool>>(storage,"AppendText",typeof(string),typeof(string));
            _list = Bind<Func<string,IReadOnlyList<string>>>(storage,"List",typeof(string));
            _delete = Bind<Func<string,bool>>(storage,"Delete",typeof(string));
            if (_read==null || _exists==null) throw new MissingMethodException("ModStorage read API");
        }

        private static T Bind<T>(object storage, string name, params Type[] args) where T : class {
            // Optional APIs (log rotation, packaged overrides) can evolve
            // independently of the cache API. Do not disable all of them together.
            try {
                var method=storage.GetType().GetMethod(name,args);
                return method==null ? null : method.CreateDelegate(typeof(T),storage) as T;
            } catch (ArgumentException) { return null; }
        }

        internal static void Initialize() {
            try {
                var api = typeof(ModManager).Assembly.GetType("MegaCrit.Sts2.Core.Modding.ModStorage");
                HasGameApi = api != null;
                if (api == null) return;
                object instance = api.GetMethod("For", new[] {typeof(string)})
                    .Invoke(null, new object[] {PerfModConfig.ModConfigId});
                Current = new ModFiles(instance);
            } catch (Exception ex) {
                // Do not put a new account's history in the old global cache.
                Diagnostics.EnqueueNote("ModStorage unavailable " + ex.GetType().Name);
            }
        }

        internal byte[] Read(string name, int limit) {
            byte[] bytes = _read(name);
            return bytes != null && bytes.Length <= limit ? bytes : null;
        }

        internal bool Write(string name, byte[] data) {
            try { return data != null && _write != null && _write(name, data); }
            catch (Exception) { return false; }
        }

        internal string[] OverrideLines() {
            const string file = PerfModConfig.ModConfigId + ".cfg";
            if (_shippedText==null || _shippedExists==null || !_shippedExists(file)) return null;
            string text = _shippedText(file);
            if (text == null) throw new IOException("Cannot read mod overrides");
            return text.TrimStart('\uFEFF').Split(new[] {"\r\n", "\n", "\r"}, StringSplitOptions.None);
        }

        // Keep file enumeration and durable writes on the existing diagnostics
        // worker. Never touch logs belonging to the game, another mod or account.
        internal ILogLineSink OpenLog(string name) {
            if (!IsSessionLog(name)) throw new ArgumentException("Unexpected log name");
            if (!CanLog) throw new NotSupportedException("ModStorage append unavailable");
            if (_list==null || _delete==null) return new SessionLog(name,_append);
            try {
                var old = new List<string>();
                foreach (string path in _list("logs"))
                    if (path!=name && IsSessionLog(path)) old.Add(path);
                old.Sort(StringComparer.Ordinal);
                for (int i=0; i<old.Count-8; ++i) _delete(old[i]);
            } catch (Exception) { /* Rotation is optional. */ }
            return new SessionLog(name,_append);
        }

        private static bool IsSessionLog(string path) {
            return path!=null && path.Length<=72 && System.Text.RegularExpressions.Regex.IsMatch(path,
                @"\Alogs/hitch_diag_[0-9]{8}_[0-9]{6}_pid[0-9]{1,10}\.log\z");
        }

        private sealed class SessionLog : ILogLineSink {
            private readonly string _name;
            private readonly Func<string,string,bool> _append;
            private readonly StringBuilder _lines=new StringBuilder(4096);
            internal SessionLog(string name,Func<string,string,bool> append) { _name=name;_append=append; }
            public void WriteLine(string line) { _lines.AppendLine(line); }
            public void Flush() {
                if (_lines.Length==0) return;
                if (!_append(_name,_lines.ToString())) throw new IOException("ModStorage session log write refused");
                _lines.Clear();
            }
            public void Dispose() { _lines.Clear(); }
        }

        // Only import valid, bounded legacy data on the first read. Never move,
        // truncate or update the old file: downgrades can still use it.
        internal string[] ReadMethods(string legacyPath) {
            try {
                if (_exists(Methods)) return AdaptiveFile.Decode(Read(Methods, AdaptiveFile.MaxFile));
                byte[] previous = AdaptiveFile.ReadLegacyBytes(legacyPath);
                string[] keys = AdaptiveFile.Decode(previous);
                if (keys.Length != 0 && !Write(Methods, previous))
                    Diagnostics.EnqueueNote("ModStorage JIT import deferred");
                return keys;
            } catch (Exception) { return Array.Empty<string>(); }
        }

        internal byte[] ReadPreferences(string path, bool refreshed) {
            const int limit = 65536;
            try {
                if (!refreshed && _exists(Preferences)) return Read(Preferences, limit);
                if (string.IsNullOrEmpty(path) || !File.Exists(path) || new FileInfo(path).Length > limit) return null;
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length > limit || !PerfModConfig.ValidSubPrefs(bytes)) return null;
                if (!Write(Preferences, bytes)) Diagnostics.EnqueueNote("ModStorage preferences import deferred");
                return bytes;
            } catch (Exception) { return null; }
        }
    }
}
