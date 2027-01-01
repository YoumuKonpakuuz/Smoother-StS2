using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Commands.Builders;
using MegaCrit.Sts2.Core.Hooks;

namespace Sts2PerfCompatFix {
    // Build a small last-priority queue from the *current* dispatch table.
    // These are predictions, never entries in the user's learned history.
    internal sealed class CombatPatchPlan {
        internal const int MaxJobs=1024, PerModule=224, MaxOwners=256;
        private const int MaxEntries=512, MaxMembers=160;
        private const BindingFlags Declared=BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        private readonly HashSet<Module> _active;
        private readonly Func<bool> _available;
        private readonly List<Type> _owners=new List<Type>();
        private readonly HashSet<Type> _visited=new HashSet<Type>();
        private readonly List<MethodInfo> _jobs=new List<MethodInfo>();
        private readonly Dictionary<Module,int> _counts=new Dictionary<Module,int>();
        private int _entries;
        internal int Failures;
        internal CombatPatchPlan(Module[] active,Func<bool> available) {
            // Ambiguous IDs have a null value and cannot match any real owner.
            _active=new HashSet<Module>(CommonPreparation.UniqueActive(active).Values);
            _available=available;
        }

        internal MethodInfo[] Collect() {
            return FromDispatch(typeof(Hook),typeof(CreatureCmd),typeof(AttackCommand));
        }

        // GetAllPatchedMethods returns a snapshot. Query the full patch lists
        // only for dispatch methods that currently have patches installed.
        // PatchMethod describes a factory without ever calling it.
        internal MethodInfo[] FromDispatch(params Type[] apis) {
            foreach(var target in Harmony.GetAllPatchedMethods()) {
                if(_entries>=MaxEntries || _owners.Count>=MaxOwners || !_available())break;
                try {
                    if(Array.IndexOf(apis,target.DeclaringType)<0)continue;
                    var info=Harmony.GetPatchInfo(target);
                    if(info==null)continue;
                    Read(info.Prefixes);
                    Read(info.Postfixes);
                    Read(info.Finalizers);
                } catch(Exception) { Failures++; }
            }
            return Finish();
        }
        private void Read(IEnumerable<Patch> patches) {
            foreach(var patch in patches) {
                if(_entries>=MaxEntries || _owners.Count>=MaxOwners || !_available())return;
                _entries++;
                try {
                    MethodInfo method=patch.PatchMethod;
                    if(method!=null)AddOwner(method.DeclaringType);
                } catch(Exception) { Failures++; }
            }
        }
        internal void AddOwner(Type type) {
            if(type!=null && _owners.Count<MaxOwners && !type.IsGenericType &&
                _active.Contains(type.Module) && _visited.Add(type))_owners.Add(type);
        }

        internal MethodInfo[] Finish() {
            // A nested patch often delegates to the immediately enclosing type.
            // Real patch owners take precedence. Do not walk to arbitrary ancestors.
            int direct=_owners.Count;
            for(int i=0;i<direct && _available();i++)AddOwner(_owners[i].DeclaringType);
            foreach(var type in _owners) {
                if(_jobs.Count>=MaxJobs || !_available())break;
                int used;
                _counts.TryGetValue(type.Module,out used);
                if(used>=PerModule)continue;
                int end=Math.Min(MaxJobs,_jobs.Count+PerModule-used);
                int start=_jobs.Count;
                try {
                    int left=MaxMembers;
                    foreach(var method in type.GetMethods(Declared)) {
                        if(_jobs.Count>=end || left--<=0 || !_available())break;
                        Offer(method);
                    }
                    // Async callbacks do their real work in MoveNext. Ignore
                    // other nested types, including unrelated sibling patches.
                    if(_jobs.Count<end && left>0 && _available()) {
                        foreach(var child in type.GetNestedTypes(BindingFlags.NonPublic)) {
                            if(_jobs.Count>=end || left--<=0 || !_available())break;
                            if(!child.IsGenericType && child.IsValueType &&
                                typeof(IAsyncStateMachine).IsAssignableFrom(child))
                                Offer(child.GetMethod("MoveNext",Declared,null,Type.EmptyTypes,null));
                        }
                    }
                } catch(Exception) { Failures++; }
                _counts[type.Module]=used+(_jobs.Count-start);
            }
            return _jobs.ToArray();
        }

        private void Offer(MethodInfo method) {
            if(method!=null && !method.IsSpecialName && CombatCodeWarmup.Eligible(method) &&
                (method.GetMethodImplementationFlags() & MethodImplAttributes.Unmanaged)==0 &&
                (method.CallingConvention & CallingConventions.VarArgs)==0)_jobs.Add(method);
        }
    }
}
