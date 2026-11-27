using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Godot;
using HarmonyLib;

namespace Sts2PerfCompatFix {
    internal struct RegentFontLookupStats {
        public bool Installed;
        public string StatusTag;
        public string Mode;
        public long TranspilerApplyCount;
        public long SlashMissSkips;
        public long ValidNameFallbacks;
        public long IndexedNodesVisited;
        public string FailureReason;
    }

    internal static class RegentFontLookupBridge {
        private static Func<Node, string, int, Node> _findNodeByNameDelegate;
        private static long _slashMissSkips;
        private static long _validNameFallbacks;
        private static long _indexedNodesVisited;

        internal static void SetFindNodeByNameDelegate(Func<Node, string, int, Node> fn) {
            Volatile.Write(ref _findNodeByNameDelegate, fn);
        }

        internal static bool ShouldSkipNamedFallbackOnMiss(string pathOrName) {
            // Godot node names cannot contain '/'; after GetNodeOrNull misses,
            // falling back to a full subtree scan for a multi-segment path can never match.
            return !string.IsNullOrEmpty(pathOrName) && pathOrName.IndexOf('/') >= 0;
        }

        public static Control FallbackFindControlOnMiss(Node root, string pathOrName) {
            if (ShouldSkipNamedFallbackOnMiss(pathOrName)) {
                Interlocked.Increment(ref _slashMissSkips);
                return null;
            }
            Interlocked.Increment(ref _validNameFallbacks);
            Func<Node, string, int, Node> fn = Volatile.Read(ref _findNodeByNameDelegate);
            if (fn == null) return null;
            return fn(root, pathOrName, 8) as Control;
        }

        public static Node FindNodeByNameIndexed(Node root, string name, int depth) {
            if (depth < 0) return null;
            Interlocked.Increment(ref _indexedNodesVisited);
            if (string.Equals(((object)root.Name).ToString(), name, StringComparison.OrdinalIgnoreCase)) {
                return root;
            }
            if (depth == 0) return null;

            int count = root.GetChildCount(false);
            for (int i = 0; i < count; i++) {
                Node child = root.GetChild(i, false);
                Node found = FindNodeByNameIndexed(child, name, depth - 1);
                if (found != null) return found;
            }
            return null;
        }

        internal static void ReadCounters(out long slashSkips, out long nameFallbacks, out long nodesVisited) {
            slashSkips = Interlocked.Read(ref _slashMissSkips);
            nameFallbacks = Interlocked.Read(ref _validNameFallbacks);
            nodesVisited = Interlocked.Read(ref _indexedNodesVisited);
        }

        internal static void ResetCounters() {
            Interlocked.Exchange(ref _slashMissSkips, 0);
            Interlocked.Exchange(ref _validNameFallbacks, 0);
            Interlocked.Exchange(ref _indexedNodesVisited, 0);
            Volatile.Write(ref _findNodeByNameDelegate, null);
        }
    }

    /// <summary>
    /// Narrow lookup-only optimization for RegentCardsAnimeRework.FontRuntimeApplier:
    /// Sub-item A: skips guaranteed-miss FindNodeByName fallback when a path contains '/'
    ///             after GetNodeOrNull(pathOrName) returns null or a non-Control.
    /// Sub-item B: replaces GetChildren(false).GetEnumerator() inside FindNodeByName with
    ///             GetChildCount(false)/GetChild(i, false) when mode == "SlashAndChildIndex".
    /// Preserves PendingVersions, CardFontOverrideLayers, Apply/Release timing, depth=8,
    /// OrdinalIgnoreCase comparison, root-first preorder, and exception semantics.
    /// </summary>
    internal static class RegentFontLookupAdapter {
        private static readonly object LifecycleSync = new object();

        private static bool _installAttempted;
        private static bool _installed;
        private static bool _inInitialInstall;
        private static string _statusTag = "NotInstalled";
        private static string _activeMode = "SlashAndChildIndex";
        private static string _failureReason;
        private static long _transpilerApplyCount;
        private static int _initialFindControlApplyCount;
        private static int _initialFindByNameApplyCount;

        private static MethodInfo _targetFindControlNode;
        private static MethodInfo _targetFindNodeByName;
        private static bool _patchSubItemB;

        private static Action<string> _infoLog = GodotInfoLog;
        private static Action<string> _warnLog = GodotWarnLog;

        private static void GodotInfoLog(string msg) {
            try { GD.Print(msg); } catch {}
        }

        private static void GodotWarnLog(string msg) {
            try { GD.PushWarning(msg); } catch {}
        }

        private static void EmitInfo(string msg) {
            Action<string> logger = Volatile.Read(ref _infoLog);
            if (logger != null) {
                try { logger(msg); } catch {}
            }
        }

        private static void EmitWarn(string msg) {
            Action<string> logger = Volatile.Read(ref _warnLog);
            if (logger != null) {
                try { logger(msg); } catch {}
            }
        }

        public static void TryInstall(Assembly regentAssembly, PatchRegistry registry) {
            TryInstall(regentAssembly, registry, null, null, GodotInfoLog, GodotWarnLog);
        }

        internal static void TryInstall(
            Assembly regentAssembly,
            PatchRegistry registry,
            Func<MethodBase, bool> externalPatchChecker,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            Action<string> infoLog,
            Action<string> warnLog
        ) {
            if (!CompatConfig.EnableRegentFontLookup || regentAssembly == null || registry == null) return;

            string adapterKey = "RegentFontLookup:" + PatchRegistry.BuildModuleKey("RegentCardsAnimeRework", regentAssembly);
            if (registry.IsAdapterCompleted(adapterKey) || _installAttempted) return;
            _installAttempted = true;
            Volatile.Write(ref _infoLog, infoLog);
            Volatile.Write(ref _warnLog, warnLog);

            string mode = CompatConfig.RegentFontLookupMode ?? "SlashAndChildIndex";
            bool includeChildIndex = string.Equals(mode, "SlashAndChildIndex", StringComparison.OrdinalIgnoreCase);
            _activeMode = includeChildIndex ? "SlashAndChildIndex" : "SlashOnly";

            Type applierType = regentAssembly.GetType("regentCardsAnimeRework.FontRuntimeApplier", false);
            if (applierType == null) {
                RecordSkip(registry, adapterKey, "TypeMissing:FontRuntimeApplier", true);
                return;
            }

            MethodInfo findControlMethod = applierType.GetMethod(
                "FindControlNode",
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static,
                null,
                new Type[] { typeof(Node), typeof(string) },
                null
            );
            MethodInfo findByNameMethod = applierType.GetMethod(
                "FindNodeByName",
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static,
                null,
                new Type[] { typeof(Node), typeof(string), typeof(int) },
                null
            );
            if (findControlMethod == null || findByNameMethod == null) {
                RecordSkip(registry, adapterKey, "TargetMethodMissing", true);
                return;
            }
            if (findControlMethod.ReturnType != typeof(Control) || findByNameMethod.ReturnType != typeof(Node)) {
                RecordSkip(registry, adapterKey, "SignatureReturnTypeMismatch", true);
                return;
            }

            Func<MethodBase, bool> checker = externalPatchChecker != null
                ? externalPatchChecker
                : CombatStateHookCapacityAdapter.HasAnyHarmonyPatch;
            string extReason;
            if (DetectExternalPatches(findControlMethod, findByNameMethod, includeChildIndex, checker, out extReason)) {
                RecordSkip(registry, adapterKey, extReason, false);
                return;
            }

            string morphReason;
            if (!VerifyAllMorphologies(findControlMethod, findByNameMethod, instructionReader, out morphReason)) {
                RecordSkip(registry, adapterKey, morphReason, true);
                return;
            }

            Func<Node, string, int, Node> fnDelegate;
            try {
                fnDelegate = (Func<Node, string, int, Node>)Delegate.CreateDelegate(
                    typeof(Func<Node, string, int, Node>),
                    findByNameMethod
                );
            } catch (Exception ex) {
                RecordSkip(registry, adapterKey, "DelegateBindFailed:" + ex.GetType().Name, true);
                return;
            }

            MethodInfo findControlTranspiler = typeof(RegentFontLookupAdapter).GetMethod(
                "FindControlNodeTranspiler",
                BindingFlags.NonPublic | BindingFlags.Static
            );
            MethodInfo findByNameTranspiler = typeof(RegentFontLookupAdapter).GetMethod(
                "FindNodeByNameTranspiler",
                BindingFlags.NonPublic | BindingFlags.Static
            );
            if (findControlTranspiler == null || (includeChildIndex && findByNameTranspiler == null)) {
                _statusTag = "Failed(TranspilerMissing)";
                _failureReason = "TranspilerMethodMissing";
                registry.Record(adapterKey, "FontRuntimeApplier.FindControlNode", HookInstallStatus.Failed, _failureReason);
                return;
            }

            RegentFontLookupBridge.SetFindNodeByNameDelegate(fnDelegate);
            _targetFindControlNode = findControlMethod;
            _targetFindNodeByName = findByNameMethod;
            _patchSubItemB = includeChildIndex;

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                lock (LifecycleSync) {
                    _failureReason = null;
                    _initialFindControlApplyCount = 0;
                    _initialFindByNameApplyCount = 0;
                    _inInitialInstall = true;
                }

                try {
                    if (!registry.TryTranspile(adapterKey, "FontRuntimeApplier.FindControlNode", findControlMethod, findControlTranspiler, applied)) {
                        if (string.IsNullOrEmpty(_failureReason)) _failureReason = "FindControlNodePatchFailed";
                        return AdapterInstallResult.Failed;
                    }
                    if (!string.IsNullOrEmpty(_failureReason) || _initialFindControlApplyCount != 1) {
                        if (string.IsNullOrEmpty(_failureReason)) {
                            _failureReason = "FindControlNodeTranspilerCount(" + _initialFindControlApplyCount + ")";
                        }
                        registry.Record(adapterKey, "FontRuntimeApplier.FindControlNode", HookInstallStatus.Unsupported, _failureReason);
                        return AdapterInstallResult.Failed;
                    }

                    if (includeChildIndex) {
                        if (!registry.TryTranspile(adapterKey, "FontRuntimeApplier.FindNodeByName", findByNameMethod, findByNameTranspiler, applied)) {
                            if (string.IsNullOrEmpty(_failureReason)) _failureReason = "FindNodeByNamePatchFailed";
                            return AdapterInstallResult.Failed;
                        }
                        if (!string.IsNullOrEmpty(_failureReason) || _initialFindByNameApplyCount != 1) {
                            if (string.IsNullOrEmpty(_failureReason)) {
                                _failureReason = "FindNodeByNameTranspilerCount(" + _initialFindByNameApplyCount + ")";
                            }
                            registry.Record(adapterKey, "FontRuntimeApplier.FindNodeByName", HookInstallStatus.Unsupported, _failureReason);
                            return AdapterInstallResult.Failed;
                        }
                    }

                    _installed = true;
                    _statusTag = "Active(" + _activeMode + ")";
                    return AdapterInstallResult.Completed;
                } finally {
                    lock (LifecycleSync) {
                        _inInitialInstall = false;
                    }
                }
            });

            if (ok) {
                EmitInfo("[Sts2PerfCompatFix] Regent FontRuntimeApplier lookup optimization installed (" + _activeMode + ").");
            } else {
                RegentFontLookupBridge.SetFindNodeByNameDelegate(null);
                if (!_statusTag.StartsWith("Unsupported(") && !_statusTag.StartsWith("Skipped(")) {
                    _statusTag = "Failed(" + (_failureReason ?? "InstallFailed") + ")";
                }
                EmitWarn("[Sts2PerfCompatFix] Regent FontRuntimeApplier lookup optimization failed (" + (_failureReason ?? "InstallFailed") + "); vanilla lookup preserved.");
            }
        }

        private static void RecordSkip(PatchRegistry registry, string adapterKey, string reason, bool unsupported) {
            _statusTag = (unsupported ? "Unsupported(" : "Skipped(") + reason + ")";
            _failureReason = reason;
            registry.Record(adapterKey, "FontRuntimeApplier.FindControlNode", HookInstallStatus.Unsupported, reason);
            EmitWarn("[Sts2PerfCompatFix] Regent FontRuntimeApplier lookup optimization skipped (" + reason + "); vanilla lookup preserved.");
        }

        private static MethodInfo ResolveNonGenericInstanceMethod(Type type, string name, Type[] paramTypes) {
            if (type == null || string.IsNullOrEmpty(name)) return null;
            MethodInfo[] all = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < all.Length; i++) {
                MethodInfo m = all[i];
                if (m.IsGenericMethod || m.IsGenericMethodDefinition) continue;
                if (!string.Equals(m.Name, name, StringComparison.Ordinal)) continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length != paramTypes.Length) continue;
                bool match = true;
                for (int j = 0; j < ps.Length; j++) {
                    if (ps[j].ParameterType != paramTypes[j]) {
                        match = false;
                        break;
                    }
                }
                if (match) return m;
            }
            return null;
        }

        internal static bool DetectExternalPatches(
            MethodInfo findControlMethod,
            MethodInfo findByNameMethod,
            bool includeChildIndex,
            Func<MethodBase, bool> checker,
            out string reason
        ) {
            reason = null;
            if (checker == null) {
                reason = "PatchCheckerMissing";
                return true;
            }

            MethodBase getNodeOrNull = ResolveNonGenericInstanceMethod(typeof(Node), "GetNodeOrNull", new Type[] { typeof(NodePath) });
            MethodBase getName = typeof(Node).GetProperty("Name", BindingFlags.Instance | BindingFlags.Public) != null
                ? typeof(Node).GetProperty("Name", BindingFlags.Instance | BindingFlags.Public).GetGetMethod(true)
                : null;
            MethodBase getChildren = ResolveNonGenericInstanceMethod(typeof(Node), "GetChildren", new Type[] { typeof(bool) });

            List<MethodBase> targets = new List<MethodBase>();
            List<string> names = new List<string>();
            targets.Add(findControlMethod); names.Add("FontRuntimeApplier.FindControlNode");
            targets.Add(findByNameMethod); names.Add("FontRuntimeApplier.FindNodeByName");
            targets.Add(getNodeOrNull); names.Add("Godot.Node.GetNodeOrNull");
            targets.Add(getName); names.Add("Godot.Node.get_Name");
            targets.Add(getChildren); names.Add("Godot.Node.GetChildren");

            if (includeChildIndex) {
                MethodBase getChildCount = ResolveNonGenericInstanceMethod(typeof(Node), "GetChildCount", new Type[] { typeof(bool) });
                MethodBase getChild = ResolveNonGenericInstanceMethod(typeof(Node), "GetChild", new Type[] { typeof(int), typeof(bool) });
                targets.Add(getChildCount); names.Add("Godot.Node.GetChildCount");
                targets.Add(getChild); names.Add("Godot.Node.GetChild");
            }

            for (int i = 0; i < targets.Count; i++) {
                if (targets[i] == null) {
                    reason = "TargetMissing:" + names[i];
                    return true;
                }
                if (checker(targets[i])) {
                    reason = "ExternalPatch:" + names[i];
                    return true;
                }
            }
            return false;
        }

        private static List<CodeInstruction> ReadOriginalInstructions(MethodBase method, Func<MethodBase, List<CodeInstruction>> reader) {
            if (method == null) return null;
            if (reader != null) return reader(method);
            return PatchProcessor.GetOriginalInstructions(method);
        }

        internal static bool VerifyAllMorphologies(
            MethodInfo findControlMethod,
            MethodInfo findByNameMethod,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out string reason
        ) {
            reason = null;
            try {
                List<CodeInstruction> fcIl = ReadOriginalInstructions(findControlMethod, instructionReader);
                if (!VerifyFindControlNodeMorphology(fcIl, findByNameMethod, out reason)) {
                    return false;
                }
                List<CodeInstruction> fnIl = ReadOriginalInstructions(findByNameMethod, instructionReader);
                if (!VerifyFindNodeByNameMorphology(fnIl, findByNameMethod, out reason)) {
                    return false;
                }
                return true;
            } catch (Exception ex) {
                reason = "MorphologyCheckException:" + ex.GetType().Name;
                return false;
            }
        }

        private static bool MethodEquals(MethodInfo a, MethodInfo b) {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            return a.MetadataToken == b.MetadataToken && a.Module == b.Module;
        }

        internal static bool VerifyFindControlNodeMorphology(
            List<CodeInstruction> il,
            MethodInfo expectedFindNodeByName,
            out string reason
        ) {
            reason = null;
            if (il == null || il.Count != 14) {
                reason = "FindControlNodeIlCountMismatch(" + (il != null ? il.Count.ToString() : "null") + ")";
                return false;
            }
            MethodInfo getNodeOrNull = ResolveNonGenericInstanceMethod(typeof(Node), "GetNodeOrNull", new Type[] { typeof(NodePath) });
            MethodInfo npImplicit = typeof(NodePath).GetMethod("op_Implicit", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(string) }, null);

            if (il[0].opcode != OpCodes.Ldarg_0
                || il[1].opcode != OpCodes.Ldarg_1
                || il[2].opcode != OpCodes.Call
                || !MethodEquals(il[2].operand as MethodInfo, npImplicit)
                || il[3].opcode != OpCodes.Callvirt
                || !MethodEquals(il[3].operand as MethodInfo, getNodeOrNull)
                || il[4].opcode != OpCodes.Isinst
                || (il[4].operand as Type) != typeof(Control)
                || il[5].opcode != OpCodes.Dup
                || (il[6].opcode != OpCodes.Brtrue_S && il[6].opcode != OpCodes.Brtrue)
                || il[7].opcode != OpCodes.Pop) {
                reason = "FindControlNodeHeadMismatch";
                return false;
            }

            if (il[8].opcode != OpCodes.Ldarg_0
                || il[9].opcode != OpCodes.Ldarg_1
                || il[10].opcode != OpCodes.Ldc_I4_8
                || il[11].opcode != OpCodes.Call
                || !MethodEquals(il[11].operand as MethodInfo, expectedFindNodeByName)
                || il[12].opcode != OpCodes.Isinst
                || (il[12].operand as Type) != typeof(Control)
                || il[13].opcode != OpCodes.Ret) {
                reason = "FindControlNodeFallbackMismatch";
                return false;
            }

            for (int i = 8; i <= 12; i++) {
                if ((il[i].labels != null && il[i].labels.Count > 0) || (il[i].blocks != null && il[i].blocks.Count > 0)) {
                    reason = "FindControlNodeFallbackHasLabelsOrBlocks";
                    return false;
                }
            }
            if (!IlGuardHelper.IsBranchTo(il, 6, OpCodes.Brtrue_S, OpCodes.Brtrue, 13)
                || IlGuardHelper.CountAllExceptionBlocks(il) != 0) {
                reason = "FindControlNodeBranchOrBlocksMismatch";
                return false;
            }
            return true;
        }

        internal static bool VerifyFindNodeByNameMorphology(
            List<CodeInstruction> il,
            MethodInfo selfMethod,
            out string reason
        ) {
            reason = null;
            if (il == null || il.Count != 63) {
                reason = "FindNodeByNameIlCountMismatch(" + (il != null ? il.Count.ToString() : "null") + ")";
                return false;
            }
            PropertyInfo nameProp = typeof(Node).GetProperty("Name", BindingFlags.Instance | BindingFlags.Public);
            MethodInfo getName = nameProp != null ? nameProp.GetGetMethod(true) : null;
            MethodInfo snToString = typeof(StringName).GetMethod("ToString", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
            MethodInfo objToString = typeof(object).GetMethod("ToString", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            MethodInfo strEquals = typeof(string).GetMethod("Equals", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(string), typeof(string), typeof(StringComparison) }, null);
            MethodInfo getChildren = ResolveNonGenericInstanceMethod(typeof(Node), "GetChildren", new Type[] { typeof(bool) });
            MethodInfo getEnumerator = typeof(Godot.Collections.Array<Node>).GetMethod("GetEnumerator", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            PropertyInfo curProp = typeof(IEnumerator<Node>).GetProperty("Current", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo getCurrent = curProp != null ? curProp.GetGetMethod(true) : null;
            MethodInfo moveNext = typeof(System.Collections.IEnumerator).GetMethod("MoveNext", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            MethodInfo dispose = typeof(IDisposable).GetMethod("Dispose", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);

            if (getName == null || (snToString == null && objToString == null) || strEquals == null
                || getChildren == null || getEnumerator == null || getCurrent == null
                || moveNext == null || dispose == null || selfMethod == null) {
                reason = "FindNodeByNameMetadataMissing";
                return false;
            }

            bool toStrOk = (objToString != null && IlGuardHelper.IsCallTo(il[12], OpCodes.Callvirt, objToString))
                || (snToString != null && (IlGuardHelper.IsCallTo(il[12], OpCodes.Callvirt, snToString) || IlGuardHelper.IsCallTo(il[12], OpCodes.Call, snToString)));

            bool structureOk =
                il[0].opcode == OpCodes.Nop
                && il[1].opcode == OpCodes.Ldarg_2
                && il[2].opcode == OpCodes.Ldc_I4_0
                && il[3].opcode == OpCodes.Clt
                && IlGuardHelper.IsStlocIndex(il[4], 0)
                && IlGuardHelper.IsLdlocIndex(il[5], 0)
                && IlGuardHelper.IsBranchTo(il, 6, OpCodes.Brfalse_S, OpCodes.Brfalse, 10)
                && il[7].opcode == OpCodes.Ldnull
                && IlGuardHelper.IsStlocIndex(il[8], 1)
                && IlGuardHelper.IsBranchTo(il, 9, OpCodes.Br_S, OpCodes.Br, 61)
                && il[10].opcode == OpCodes.Ldarg_0
                && IlGuardHelper.IsCallTo(il[11], OpCodes.Callvirt, getName)
                && toStrOk
                && il[13].opcode == OpCodes.Ldarg_1
                && il[14].opcode == OpCodes.Ldc_I4_5
                && IlGuardHelper.IsCallTo(il[15], OpCodes.Call, strEquals)
                && IlGuardHelper.IsStlocIndex(il[16], 2)
                && IlGuardHelper.IsLdlocIndex(il[17], 2)
                && IlGuardHelper.IsBranchTo(il, 18, OpCodes.Brfalse_S, OpCodes.Brfalse, 22)
                && il[19].opcode == OpCodes.Ldarg_0
                && IlGuardHelper.IsStlocIndex(il[20], 1)
                && IlGuardHelper.IsBranchTo(il, 21, OpCodes.Br_S, OpCodes.Br, 61)
                && il[22].opcode == OpCodes.Nop
                && il[23].opcode == OpCodes.Ldarg_0
                && il[24].opcode == OpCodes.Ldc_I4_0
                && IlGuardHelper.IsCallTo(il[25], OpCodes.Callvirt, getChildren)
                && IlGuardHelper.IsCallTo(il[26], OpCodes.Callvirt, getEnumerator)
                && IlGuardHelper.IsStlocIndex(il[27], 3)
                && IlGuardHelper.IsBranchTo(il, 28, OpCodes.Br_S, OpCodes.Br, 48)
                && IlGuardHelper.IsLdlocIndex(il[29], 3)
                && IlGuardHelper.IsCallTo(il[30], OpCodes.Callvirt, getCurrent)
                && IlGuardHelper.IsStlocIndex(il[31], 4)
                && IlGuardHelper.IsLdlocIndex(il[32], 4)
                && il[33].opcode == OpCodes.Ldarg_1
                && il[34].opcode == OpCodes.Ldarg_2
                && il[35].opcode == OpCodes.Ldc_I4_1
                && il[36].opcode == OpCodes.Sub
                && IlGuardHelper.IsCallTo(il[37], OpCodes.Call, selfMethod)
                && IlGuardHelper.IsStlocIndex(il[38], 5)
                && IlGuardHelper.IsLdlocIndex(il[39], 5)
                && il[40].opcode == OpCodes.Ldnull
                && il[41].opcode == OpCodes.Cgt_Un
                && IlGuardHelper.IsStlocIndex(il[42], 6)
                && IlGuardHelper.IsLdlocIndex(il[43], 6)
                && IlGuardHelper.IsBranchTo(il, 44, OpCodes.Brfalse_S, OpCodes.Brfalse, 48)
                && IlGuardHelper.IsLdlocIndex(il[45], 5)
                && IlGuardHelper.IsStlocIndex(il[46], 1)
                && IlGuardHelper.IsBranchTo(il, 47, OpCodes.Leave_S, OpCodes.Leave, 61)
                && IlGuardHelper.IsLdlocIndex(il[48], 3)
                && IlGuardHelper.IsCallTo(il[49], OpCodes.Callvirt, moveNext)
                && IlGuardHelper.IsBranchTo(il, 50, OpCodes.Brtrue_S, OpCodes.Brtrue, 29)
                && IlGuardHelper.IsBranchTo(il, 51, OpCodes.Leave_S, OpCodes.Leave, 58)
                && IlGuardHelper.IsLdlocIndex(il[52], 3)
                && IlGuardHelper.IsBranchTo(il, 53, OpCodes.Brfalse_S, OpCodes.Brfalse, 57)
                && IlGuardHelper.IsLdlocIndex(il[54], 3)
                && IlGuardHelper.IsCallTo(il[55], OpCodes.Callvirt, dispose)
                && il[56].opcode == OpCodes.Nop
                && il[57].opcode == OpCodes.Endfinally
                && il[58].opcode == OpCodes.Ldnull
                && IlGuardHelper.IsStlocIndex(il[59], 1)
                && IlGuardHelper.IsBranchTo(il, 60, OpCodes.Br_S, OpCodes.Br, 61)
                && IlGuardHelper.IsLdlocIndex(il[61], 1)
                && il[62].opcode == OpCodes.Ret;

            if (!structureOk) {
                reason = "FindNodeByNameMorphologyMismatch";
                return false;
            }

            if (IlGuardHelper.CountAllExceptionBlocks(il) != 3
                || !IlGuardHelper.HasBlockType(il[28], ExceptionBlockType.BeginExceptionBlock)
                || !IlGuardHelper.HasBlockType(il[52], ExceptionBlockType.BeginFinallyBlock)
                || !IlGuardHelper.HasBlockType(il[57], ExceptionBlockType.EndExceptionBlock)) {
                reason = "FindNodeByNameExceptionRegionMismatch";
                return false;
            }
            return true;
        }

        private static IEnumerable<CodeInstruction> FindControlNodeTranspiler(IEnumerable<CodeInstruction> instructions) {
            List<CodeInstruction> original = new List<CodeInstruction>(instructions);
            MethodInfo fallbackMethod = typeof(RegentFontLookupBridge).GetMethod(
                "FallbackFindControlOnMiss",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new Type[] { typeof(Node), typeof(string) },
                null
            );

            string failReason = null;
            if (fallbackMethod == null
                || _targetFindNodeByName == null
                || !VerifyFindControlNodeMorphology(original, _targetFindNodeByName, out failReason)) {
                string reason = fallbackMethod == null ? "FallbackBridgeMissing" : (failReason ?? "FindControlNodeChanged");
                HandleTranspilerFailure(reason);
                return original;
            }

            if (_inInitialInstall) {
                _initialFindControlApplyCount++;
            }
            Interlocked.Increment(ref _transpilerApplyCount);

            List<CodeInstruction> rewritten = new List<CodeInstruction>(12);
            for (int i = 0; i <= 7; i++) {
                rewritten.Add(original[i]);
            }
            rewritten.Add(new CodeInstruction(OpCodes.Ldarg_0));
            rewritten.Add(new CodeInstruction(OpCodes.Ldarg_1));
            rewritten.Add(new CodeInstruction(OpCodes.Call, fallbackMethod));
            rewritten.Add(original[13]);
            return rewritten;
        }

        private static IEnumerable<CodeInstruction> FindNodeByNameTranspiler(IEnumerable<CodeInstruction> instructions) {
            List<CodeInstruction> original = new List<CodeInstruction>(instructions);
            MethodInfo indexedMethod = typeof(RegentFontLookupBridge).GetMethod(
                "FindNodeByNameIndexed",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new Type[] { typeof(Node), typeof(string), typeof(int) },
                null
            );

            string failReason = null;
            if (indexedMethod == null
                || !_patchSubItemB
                || _targetFindNodeByName == null
                || !VerifyFindNodeByNameMorphology(original, _targetFindNodeByName, out failReason)) {
                string reason = indexedMethod == null ? "IndexedBridgeMissing" : (failReason ?? "FindNodeByNameChanged");
                HandleTranspilerFailure(reason);
                return original;
            }

            if (_inInitialInstall) {
                _initialFindByNameApplyCount++;
            }
            Interlocked.Increment(ref _transpilerApplyCount);

            List<CodeInstruction> rewritten = new List<CodeInstruction>(5);
            rewritten.Add(new CodeInstruction(OpCodes.Ldarg_0));
            rewritten.Add(new CodeInstruction(OpCodes.Ldarg_1));
            rewritten.Add(new CodeInstruction(OpCodes.Ldarg_2));
            rewritten.Add(new CodeInstruction(OpCodes.Call, indexedMethod));
            rewritten.Add(new CodeInstruction(OpCodes.Ret));
            return rewritten;
        }

        private static void HandleTranspilerFailure(string reason) {
            if (_inInitialInstall) {
                _failureReason = reason;
            } else {
                _installed = false;
                _failureReason = reason;
                _statusTag = "Deactivated(" + reason + ")";
                EmitWarn("[Sts2PerfCompatFix] Regent FontRuntimeApplier lookup optimization deactivated on re-transpile: " + reason);
                Diagnostics.EnqueueNote("REGENT_FONT_LOOKUP_DEACTIVATED reason=" + reason);
            }
        }

        public static RegentFontLookupStats GetStatsSnapshot() {
            RegentFontLookupStats stats = new RegentFontLookupStats();
            stats.Installed = _installed;
            stats.StatusTag = _statusTag;
            stats.Mode = _activeMode;
            stats.TranspilerApplyCount = Interlocked.Read(ref _transpilerApplyCount);
            stats.FailureReason = _failureReason;
            RegentFontLookupBridge.ReadCounters(out stats.SlashMissSkips, out stats.ValidNameFallbacks, out stats.IndexedNodesVisited);
            return stats;
        }

        internal static void ResetForTests() {
            lock (LifecycleSync) {
                _installAttempted = false;
                _installed = false;
                _inInitialInstall = false;
                _statusTag = "NotInstalled";
                _activeMode = "SlashAndChildIndex";
                _failureReason = null;
                Interlocked.Exchange(ref _transpilerApplyCount, 0);
                _initialFindControlApplyCount = 0;
                _initialFindByNameApplyCount = 0;
                _targetFindControlNode = null;
                _targetFindNodeByName = null;
                _patchSubItemB = false;
                RegentFontLookupBridge.ResetCounters();
                Volatile.Write(ref _infoLog, GodotInfoLog);
                Volatile.Write(ref _warnLog, GodotWarnLog);
            }
        }
    }
}
