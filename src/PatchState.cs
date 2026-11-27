using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace Sts2PerfCompatFix {
    internal enum HookInstallStatus {
        Installed = 0,
        Unsupported = 1,
        Failed = 2,
        RolledBack = 3,
        RemovalFailed = 4,
        RestartRequired = 5
    }

    internal enum AdapterInstallResult {
        Failed = 0,
        Completed = 1,
        Degraded = 2
    }

    internal enum AdapterState {
        NotInstalled = 0,
        Completed = 1,
        Degraded = 2,
        RolledBack = 3,
        Failed = 4
    }

    internal sealed class HookRecord {
        public string AdapterTag;
        public string TargetDesc;
        public HookInstallStatus Status;
        public string Detail;
    }

    internal sealed class AppliedPatch {
        public string AdapterKey;
        public string TargetDesc;
        public MethodBase Original;
        public MethodInfo PatchMethod;
    }

    internal sealed class ActiveHookEntry {
        public string AdapterKey;
        public string TargetDesc;
        public MethodBase Original;
        public MethodInfo PatchMethod;
        public bool RemovalFailed;
    }

    internal interface IPatchBackend {
        void Apply(MethodBase target, MethodInfo prefix, MethodInfo postfix, MethodInfo finalizer);
        void Remove(MethodBase target, MethodInfo patchMethod);
    }

    internal interface ITranspilerPatchBackend : IPatchBackend {
        void ApplyWithTranspiler(MethodBase target, MethodInfo prefix, MethodInfo postfix, MethodInfo transpiler, MethodInfo finalizer);
    }

    internal sealed class PatchCoordinator {
        private sealed class AssemblyIdBox {
            public long InstanceId;
        }

        private sealed class QueuedMarker {
        }

        private static long _nextAssemblyInstanceId;
        private static readonly ConditionalWeakTable<Assembly, AssemblyIdBox> AssemblyIds = new ConditionalWeakTable<Assembly, AssemblyIdBox>();

        private readonly object _sync = new object();
        private readonly IPatchBackend _backend;
        private readonly HashSet<string> _completedAdapters = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, AdapterState> _adapterStates = new Dictionary<string, AdapterState>(StringComparer.Ordinal);
        private readonly Dictionary<string, WeakReference> _boundModAssemblies = new Dictionary<string, WeakReference>(StringComparer.OrdinalIgnoreCase);
        private readonly List<ActiveHookEntry> _activeHooks = new List<ActiveHookEntry>();
        private readonly List<HookRecord> _events = new List<HookRecord>();
        private readonly Queue<WeakReference> _pendingAssemblies = new Queue<WeakReference>();
        private readonly ConditionalWeakTable<Assembly, QueuedMarker> _queuedAssemblies = new ConditionalWeakTable<Assembly, QueuedMarker>();
        private int _hasPendingAssemblies;

        internal object SyncLockForTest {
            get { return _sync; }
        }

        public PatchCoordinator(IPatchBackend backend) {
            _backend = backend;
        }

        public static long GetAssemblyInstanceId(Assembly asm) {
            if (asm == null) return 0L;
            AssemblyIdBox box;
            if (!AssemblyIds.TryGetValue(asm, out box)) {
                AssemblyIdBox created = new AssemblyIdBox {
                    InstanceId = Interlocked.Increment(ref _nextAssemblyInstanceId)
                };
                box = AssemblyIds.GetValue(asm, delegate { return created; });
            }
            return box.InstanceId;
        }

        public static string BuildModuleKey(string adapterName, Assembly asm) {
            if (asm == null) return adapterName + ":null";
            Guid mvid = Guid.Empty;
            try { mvid = asm.ManifestModule.ModuleVersionId; } catch {}
            long instId = GetAssemblyInstanceId(asm);
            return adapterName + "#inst" + instId + ":" + mvid.ToString("N");
        }

        public void EnqueueAssemblyLoad(Assembly asm) {
            if (asm == null) return;
            lock (_sync) {
                QueuedMarker existing;
                if (_queuedAssemblies.TryGetValue(asm, out existing)) return;
                _queuedAssemblies.Add(asm, new QueuedMarker());
                _pendingAssemblies.Enqueue(new WeakReference(asm));
                Volatile.Write(ref _hasPendingAssemblies, 1);
            }
        }

        public List<Assembly> DrainPendingAssemblies() {
            if (Volatile.Read(ref _hasPendingAssemblies) == 0) return null;
            List<Assembly> list = null;
            lock (_sync) {
                Volatile.Write(ref _hasPendingAssemblies, 0);
                while (_pendingAssemblies.Count > 0) {
                    WeakReference wr = _pendingAssemblies.Dequeue();
                    Assembly asm = wr.Target as Assembly;
                    if (asm != null) {
                        if (list == null) list = new List<Assembly>();
                        list.Add(asm);
                    }
                }
            }
            return list;
        }

        public bool CheckRestartRequiredForModReload(string modName, Assembly asm) {
            if (string.IsNullOrEmpty(modName) || asm == null) return false;
            lock (_sync) {
                WeakReference wr;
                if (_boundModAssemblies.TryGetValue(modName, out wr)) {
                    Assembly bound = wr.Target as Assembly;
                    if (bound != null && ReferenceEquals(bound, asm)) {
                        return false;
                    }
                    // A different load instance of the same mod arrived (either live or after unload)
                    RecordLocked(
                        modName + "#inst" + GetAssemblyInstanceId(asm),
                        "HotReload",
                        HookInstallStatus.RestartRequired,
                        "Distinct load instance detected after prior binding; Batch A requires game restart"
                    );
                    return true;
                }
            }
            return false;
        }

        public void MarkModAssemblyBound(string modName, Assembly asm) {
            if (string.IsNullOrEmpty(modName) || asm == null) return;
            lock (_sync) {
                _boundModAssemblies[modName] = new WeakReference(asm);
            }
        }

        public bool IsAdapterCompleted(string adapterKey) {
            lock (_sync) {
                return _completedAdapters.Contains(adapterKey);
            }
        }

        public AdapterState GetAdapterState(string adapterKey) {
            lock (_sync) {
                AdapterState st;
                return _adapterStates.TryGetValue(adapterKey, out st) ? st : AdapterState.NotInstalled;
            }
        }

        public int ActiveHookCount {
            get {
                lock (_sync) {
                    int n = 0;
                    for (int i = 0; i < _activeHooks.Count; i++) {
                        if (!_activeHooks[i].RemovalFailed) n++;
                    }
                    return n;
                }
            }
        }

        public int RemovalFailureCount {
            get {
                lock (_sync) {
                    int n = 0;
                    for (int i = 0; i < _activeHooks.Count; i++) {
                        if (_activeHooks[i].RemovalFailed) n++;
                    }
                    return n;
                }
            }
        }

        public bool InstallAdapter(string adapterKey, Func<List<AppliedPatch>, AdapterInstallResult> installAction) {
            lock (_sync) {
                if (_completedAdapters.Contains(adapterKey)) return false;
                if (HasRemovalFailureForAdapterLocked(adapterKey)) {
                    RecordLocked(adapterKey, "<adapter_init>", HookInstallStatus.RestartRequired, "Prior rollback had RemovalFailed; restart required before retry");
                    _adapterStates[adapterKey] = AdapterState.Failed;
                    return false;
                }
            }

            List<AppliedPatch> applied = new List<AppliedPatch>();
            AdapterInstallResult result = AdapterInstallResult.Failed;
            Exception err = null;
            try {
                result = installAction(applied);
            } catch (Exception ex) {
                result = AdapterInstallResult.Failed;
                err = ex;
            }

            if (result == AdapterInstallResult.Completed || result == AdapterInstallResult.Degraded) {
                lock (_sync) {
                    _completedAdapters.Add(adapterKey);
                    _adapterStates[adapterKey] = (result == AdapterInstallResult.Degraded) ? AdapterState.Degraded : AdapterState.Completed;
                }
                return true;
            }

            bool hadApplied = applied.Count > 0;
            bool rollbackOk = RollbackPatches(adapterKey, applied);
            lock (_sync) {
                _adapterStates[adapterKey] = (err == null && hadApplied && rollbackOk) ? AdapterState.RolledBack : AdapterState.Failed;
            }
            if (err != null) {
                Record(adapterKey, "<adapter_init>", HookInstallStatus.Failed, err.GetType().Name + ": " + err.Message);
            }
            return false;
        }

        public bool TryPatchExact(
            string adapterKey,
            string targetDesc,
            MethodBase target,
            bool expectedIsStatic,
            Type expectedReturnType,
            Type[] expectedParamTypes,
            MethodInfo prefix,
            MethodInfo postfix,
            MethodInfo finalizer,
            List<AppliedPatch> applied
        ) {
            if (target == null) {
                Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, "Method not found");
                return false;
            }
            if (target.IsAbstract || target.IsGenericMethodDefinition) {
                Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, "Abstract or generic definition");
                return false;
            }
            if (target.IsStatic != expectedIsStatic) {
                Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, "Static/instance mismatch");
                return false;
            }
            MethodInfo mi = target as MethodInfo;
            if (expectedReturnType != null && (mi == null || mi.ReturnType != expectedReturnType)) {
                Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, "Return type mismatch");
                return false;
            }
            if (expectedParamTypes != null) {
                ParameterInfo[] ps = target.GetParameters();
                if (ps.Length != expectedParamTypes.Length) {
                    Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, "Param count mismatch");
                    return false;
                }
                for (int i = 0; i < ps.Length; i++) {
                    if (expectedParamTypes[i] != null && ps[i].ParameterType != expectedParamTypes[i]) {
                        Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, "Param[" + i + "] type mismatch: " + ps[i].ParameterType.Name);
                        return false;
                    }
                }
            }
            return TryPatch(adapterKey, targetDesc, target, prefix, postfix, finalizer, applied);
        }

        public bool TryPatch(
            string adapterKey,
            string targetDesc,
            MethodBase target,
            MethodInfo prefix,
            MethodInfo postfix,
            MethodInfo finalizer,
            List<AppliedPatch> applied
        ) {
            if (target == null) {
                Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, "Method not found");
                return false;
            }
            if (target.IsAbstract || target.IsGenericMethodDefinition) {
                Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, "Abstract or generic definition");
                return false;
            }

            try {
                _backend.Apply(target, prefix, postfix, finalizer);
                List<ActiveHookEntry> newEntries = new List<ActiveHookEntry>(3);
                if (prefix != null) {
                    if (applied != null) applied.Add(new AppliedPatch { AdapterKey = adapterKey, TargetDesc = targetDesc, Original = target, PatchMethod = prefix });
                    newEntries.Add(new ActiveHookEntry { AdapterKey = adapterKey, TargetDesc = targetDesc, Original = target, PatchMethod = prefix });
                }
                if (postfix != null) {
                    if (applied != null) applied.Add(new AppliedPatch { AdapterKey = adapterKey, TargetDesc = targetDesc, Original = target, PatchMethod = postfix });
                    newEntries.Add(new ActiveHookEntry { AdapterKey = adapterKey, TargetDesc = targetDesc, Original = target, PatchMethod = postfix });
                }
                if (finalizer != null) {
                    if (applied != null) applied.Add(new AppliedPatch { AdapterKey = adapterKey, TargetDesc = targetDesc, Original = target, PatchMethod = finalizer });
                    newEntries.Add(new ActiveHookEntry { AdapterKey = adapterKey, TargetDesc = targetDesc, Original = target, PatchMethod = finalizer });
                }
                lock (_sync) {
                    for (int i = 0; i < newEntries.Count; i++) {
                        _activeHooks.Add(newEntries[i]);
                    }
                    RecordLocked(adapterKey, targetDesc, HookInstallStatus.Installed, null);
                }
                return true;
            } catch (Exception ex) {
                Record(adapterKey, targetDesc, HookInstallStatus.Failed, ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        public bool TryTranspile(
            string adapterKey,
            string targetDesc,
            MethodBase target,
            MethodInfo transpiler,
            List<AppliedPatch> applied
        ) {
            if (target == null || transpiler == null) {
                Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, "Target or transpiler missing");
                return false;
            }
            if (target.IsAbstract || target.IsGenericMethodDefinition) {
                Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, "Abstract or generic definition");
                return false;
            }
            ITranspilerPatchBackend tb = _backend as ITranspilerPatchBackend;
            if (tb == null) {
                Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, "Backend lacks transpiler support");
                return false;
            }
            try {
                tb.ApplyWithTranspiler(target, null, null, transpiler, null);
                if (applied != null) {
                    applied.Add(new AppliedPatch { AdapterKey = adapterKey, TargetDesc = targetDesc, Original = target, PatchMethod = transpiler });
                }
                lock (_sync) {
                    _activeHooks.Add(new ActiveHookEntry { AdapterKey = adapterKey, TargetDesc = targetDesc, Original = target, PatchMethod = transpiler });
                    RecordLocked(adapterKey, targetDesc, HookInstallStatus.Installed, null);
                }
                return true;
            } catch (Exception ex) {
                Record(adapterKey, targetDesc, HookInstallStatus.Failed, ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        public void Record(string adapterKey, string targetDesc, HookInstallStatus status, string detail) {
            lock (_sync) {
                RecordLocked(adapterKey, targetDesc, status, detail);
            }
        }

        private void RecordLocked(string adapterKey, string targetDesc, HookInstallStatus status, string detail) {
            _events.Add(new HookRecord {
                AdapterTag = adapterKey,
                TargetDesc = targetDesc,
                Status = status,
                Detail = detail
            });
        }

        private bool RollbackPatches(string adapterKey, List<AppliedPatch> applied) {
            if (_backend == null || applied == null || applied.Count == 0) return true;
            bool allRemoved = true;
            for (int i = applied.Count - 1; i >= 0; i--) {
                AppliedPatch item = applied[i];
                if (item.Original == null || item.PatchMethod == null) continue;
                try {
                    _backend.Remove(item.Original, item.PatchMethod);
                    lock (_sync) {
                        RemoveActiveHookLocked(item.Original, item.PatchMethod);
                        RecordLocked(adapterKey, item.TargetDesc, HookInstallStatus.RolledBack, item.PatchMethod.Name);
                    }
                } catch (Exception ex) {
                    allRemoved = false;
                    lock (_sync) {
                        MarkRemovalFailedLocked(item.Original, item.PatchMethod);
                        RecordLocked(adapterKey, item.TargetDesc, HookInstallStatus.RemovalFailed, ex.GetType().Name + ": " + ex.Message);
                    }
                }
            }
            return allRemoved;
        }

        private void RemoveActiveHookLocked(MethodBase orig, MethodInfo patch) {
            for (int i = _activeHooks.Count - 1; i >= 0; i--) {
                ActiveHookEntry e = _activeHooks[i];
                if (e.Original == orig && e.PatchMethod == patch) {
                    _activeHooks.RemoveAt(i);
                    return;
                }
            }
        }

        private void MarkRemovalFailedLocked(MethodBase orig, MethodInfo patch) {
            for (int i = _activeHooks.Count - 1; i >= 0; i--) {
                ActiveHookEntry e = _activeHooks[i];
                if (e.Original == orig && e.PatchMethod == patch) {
                    e.RemovalFailed = true;
                    return;
                }
            }
        }

        private bool HasRemovalFailureForAdapterLocked(string adapterKey) {
            for (int i = 0; i < _activeHooks.Count; i++) {
                ActiveHookEntry e = _activeHooks[i];
                if (e.RemovalFailed && string.Equals(e.AdapterKey, adapterKey, StringComparison.Ordinal)) {
                    return true;
                }
            }
            return false;
        }

        public string BuildStatusSummary() {
            int activeHooks = 0;
            int removalFailed = 0;
            int adOk = 0;
            int adDeg = 0;
            int adRb = 0;
            int adFail = 0;
            int evUnsup = 0;
            int evFail = 0;
            int evRb = 0;
            int evRestart = 0;
            StringBuilder issues = new StringBuilder();

            lock (_sync) {
                for (int i = 0; i < _activeHooks.Count; i++) {
                    if (_activeHooks[i].RemovalFailed) removalFailed++;
                    else activeHooks++;
                }
                foreach (KeyValuePair<string, AdapterState> kv in _adapterStates) {
                    if (kv.Value == AdapterState.Completed) adOk++;
                    else if (kv.Value == AdapterState.Degraded) adDeg++;
                    else if (kv.Value == AdapterState.RolledBack) adRb++;
                    else if (kv.Value == AdapterState.Failed) adFail++;
                }
                for (int i = 0; i < _events.Count; i++) {
                    HookRecord r = _events[i];
                    if (r.Status == HookInstallStatus.Unsupported) {
                        evUnsup++;
                        if (issues.Length > 0) issues.Append("; ");
                        issues.Append(r.AdapterTag).Append("/").Append(r.TargetDesc).Append(":Unsupported(").Append(r.Detail ?? "").Append(")");
                    } else if (r.Status == HookInstallStatus.Failed) {
                        evFail++;
                        if (issues.Length > 0) issues.Append("; ");
                        issues.Append(r.AdapterTag).Append("/").Append(r.TargetDesc).Append(":Failed(").Append(r.Detail ?? "").Append(")");
                    } else if (r.Status == HookInstallStatus.RemovalFailed) {
                        if (issues.Length > 0) issues.Append("; ");
                        issues.Append(r.AdapterTag).Append("/").Append(r.TargetDesc).Append(":RemovalFailed(").Append(r.Detail ?? "").Append(")");
                    } else if (r.Status == HookInstallStatus.RestartRequired) {
                        evRestart++;
                        if (issues.Length > 0) issues.Append("; ");
                        issues.Append(r.AdapterTag).Append("/").Append(r.TargetDesc).Append(":RestartRequired");
                    } else if (r.Status == HookInstallStatus.RolledBack) {
                        evRb++;
                    }
                }
            }

            StringBuilder sb = new StringBuilder(256);
            sb.Append("ActiveHooks=").Append(activeHooks);
            sb.Append(" RemovalFailed=").Append(removalFailed);
            sb.Append(" Adapters(Ok=").Append(adOk);
            sb.Append(",Deg=").Append(adDeg);
            sb.Append(",RB=").Append(adRb);
            sb.Append(",Fail=").Append(adFail).Append(")");
            sb.Append(" Events(Unsup=").Append(evUnsup);
            sb.Append(",Fail=").Append(evFail);
            sb.Append(",RB=").Append(evRb);
            sb.Append(",RestartReq=").Append(evRestart).Append(")");
            if (issues.Length > 0) {
                sb.Append(" Issues=[").Append(issues.ToString()).Append("]");
            }
            return sb.ToString();
        }
    }

    internal static class MethodLookup {
        public static MethodInfo ResolveNonGenericMethodExact(
            Type declaringType,
            string methodName,
            BindingFlags flags,
            bool expectedIsStatic,
            Type expectedReturnType,
            Type[] expectedParamTypes,
            out string failureDetail
        ) {
            failureDetail = null;
            if (declaringType == null) {
                failureDetail = "Declaring type null";
                return null;
            }
            if (string.IsNullOrEmpty(methodName)) {
                failureDetail = "Method name empty";
                return null;
            }

            MethodInfo[] candidates;
            try {
                candidates = declaringType.GetMethods(flags);
            } catch (Exception ex) {
                failureDetail = "GetMethods threw " + ex.GetType().Name + ": " + ex.Message;
                return null;
            }

            MethodInfo matched = null;
            int matchCount = 0;
            int genericSkipped = 0;
            for (int i = 0; i < candidates.Length; i++) {
                MethodInfo m = candidates[i];
                if (m == null || !string.Equals(m.Name, methodName, StringComparison.Ordinal)) continue;
                if (m.IsStatic != expectedIsStatic) continue;
                if (m.IsAbstract) continue;
                if (m.IsGenericMethodDefinition || m.IsGenericMethod || m.ContainsGenericParameters) {
                    genericSkipped++;
                    continue;
                }
                if (expectedReturnType != null && m.ReturnType != expectedReturnType) continue;
                if (expectedParamTypes != null) {
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length != expectedParamTypes.Length) continue;
                    bool paramsMatch = true;
                    for (int j = 0; j < ps.Length; j++) {
                        if (expectedParamTypes[j] != null && ps[j].ParameterType != expectedParamTypes[j]) {
                            paramsMatch = false;
                            break;
                        }
                    }
                    if (!paramsMatch) continue;
                }
                matched = m;
                matchCount++;
            }

            if (matchCount == 1) {
                return matched;
            }
            if (matchCount > 1) {
                failureDetail = "Ambiguous non-generic matches (" + matchCount + ") for " + declaringType.Name + "." + methodName;
                return null;
            }
            failureDetail = genericSkipped > 0
                ? "No non-generic overload matched (genericSkipped=" + genericSkipped + ")"
                : "No overload matched";
            return null;
        }
    }
}
