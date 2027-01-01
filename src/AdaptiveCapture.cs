using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;

namespace Sts2PerfCompatFix {
    internal static class AdaptiveFile {
        private const string Header="Smoother-Metadata-1\n";
        internal const int Limit=16384, MaxFile=2097152;
        private static readonly string[] Empty=new string[0];

        internal static string[] Read(string path) {
            return Decode(ReadLegacyBytes(path));
        }

        internal static byte[] ReadLegacyBytes(string path) {
            if(string.IsNullOrEmpty(path) || !File.Exists(path))return null;
            try {
                byte[] data;
                using(var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete)) {
                    long n=input.Length;
                    if(n<=Header.Length+65 || n>MaxFile)return null;
                    data=new byte[(int)n];
                    input.ReadExactly(data,0,data.Length);
                }
                return data;
            } catch (Exception) { return null; }
        }

        internal static string[] Decode(byte[] data) {
            if(data==null || data.Length<=Header.Length+65 || data.Length>MaxFile)return Empty;
            try {
                int start=Header.Length+65;
                if(Encoding.ASCII.GetString(data,0,Header.Length)!=Header || data[start-1]!=10)return Empty;
                byte[] digest;
                using(var sha=SHA256.Create())digest=sha.ComputeHash(data,start,data.Length-start);
                if(Convert.ToHexString(digest)!=Encoding.ASCII.GetString(data,Header.Length,64))return Empty;
                int count=0,line=0;
                for(int i=start;i<data.Length;i++) {
                    if(data[i]==10) {
                        if(++count>Limit || line<48)return Empty;
                        line=0;
                    } else if(++line>AdaptiveMap.KeyLimit || data[i]<35 || data[i]>122)return Empty;
                }
                if(line!=0)return Empty;
                return Encoding.ASCII.GetString(data,start,data.Length-start).Split(new[]{'\n'},StringSplitOptions.RemoveEmptyEntries);
            } catch(Exception) { return Empty; }
        }

        internal static byte[] Encode(string[] keys) {
            if(keys==null || keys.Length>Limit || keys.Length==0)return null;
            var payload=Encoding.ASCII.GetBytes(string.Join("\n",keys)+"\n");
            var prefix=Encoding.ASCII.GetBytes(Header+Convert.ToHexString(SHA256.HashData(payload))+"\n");
            if(payload.Length+prefix.Length>MaxFile)return null;
            byte[] result=new byte[prefix.Length+payload.Length];
            prefix.CopyTo(result,0);
            payload.CopyTo(result,prefix.Length);
            return result;
        }

        internal static void Write(string path,string[] keys) {
            var bytes=Encode(keys);
            if(bytes==null)return;
            string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            bool created=false;
            try {
                using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {
                    created=true;
                    stream.Write(bytes,0,bytes.Length);
                }
                File.Move(temp,path,true);
                created=false;
            } finally {
                if(created)try { File.Delete(temp); } catch(IOException) { }
            }
        }
    }

    // The installed Harmony library may already publish compiled method events.
    // No new native hook, ETW listener or per-process runtime setting is needed.
    // Never retain a code address. Only the main thread writes the fixed buffer.
    internal static class AdaptiveCapture {
        private const int Capacity=8192;
        private static string path;
        private static EventInfo hook;
        private static object source;
        private static Delegate handler;
        private static int thread,count;
        private static MethodBase[] hits,spare;
        private static volatile bool listen,active,loaded,busy;
        private static AdaptiveMap map;
        private static string[] previous;
        private static double until;
        private static volatile bool finish;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Observed(RuntimeMethodHandle methodHandle, MethodBase method, IntPtr codeStart, IntPtr codeRw, ulong codeSize) {
            if(!listen || Environment.CurrentManagedThreadId!=thread || (object)method==null)return;
            int index=count;
            if((uint)index<Capacity) { hits[index]=method; count=index+1; }
        }

        internal static void Begin() {
            if(active || typeof(AdaptiveCapture).Assembly.IsCollectible)return;
            try {
                if(ModFiles.HasGameApi && ModFiles.Current==null)return;
                path=Godot.ProjectSettings.GlobalizePath("user://"+ModFiles.Methods);
                if(!Path.IsPathFullyQualified(path)) {
                    path=null;
                    if(ModFiles.Current==null)return;
                }
                Assembly harmony=typeof(Harmony).Assembly;
                var tt=harmony.GetType("MonoMod.Core.Platforms.PlatformTriple",true);
                var ir=harmony.GetType("MonoMod.Core.Platforms.IRuntime",true);
                object platform=tt.GetProperty("Current").GetValue(null,null);
                source=tt.GetProperty("Runtime").GetValue(platform,null);
                hook=ir.GetEvent("OnMethodCompiled");
                thread=Environment.CurrentManagedThreadId;
                hits=new MethodBase[Capacity];
                var fn=typeof(AdaptiveCapture).GetMethod("Observed",BindingFlags.Static|BindingFlags.NonPublic);
                RuntimeHelpers.PrepareMethod(fn.MethodHandle);
                handler=Delegate.CreateDelegate(hook.EventHandlerType,fn);
                hook.AddEventHandler(source,handler);
                active=true;
            } catch(Exception ex) {
                Diagnostics.EnqueueNote("Adaptive capture unavailable "+ex.GetType().Name);
            }
        }
        internal static string[] Load(AdaptiveMap allowed, out bool available) {
            map=allowed;
            available=active;
            previous=!available ? Array.Empty<string>() : ModFiles.Current!=null
                ? ModFiles.Current.ReadMethods(path) : AdaptiveFile.Read(path);
            loaded=true;
            return previous;
        }
        internal static void CancelCapture() { finish=true; }
        internal static void Stop() {
            listen=false;
            if(!active)return;
            active=false;
            try { hook.RemoveEventHandler(source,handler); } catch(Exception) { }
            if(Environment.CurrentManagedThreadId==thread)hits=null;
            spare=null;
            hook=null;
            handler=null;
            source=null;
        }
        internal static void Pump(double now) {
            if(!active)return;
            try {
                if((CombatCodeWarmup.Settled && !loaded) || finish || Diagnostics.IsShuttingDown) { Stop();return; }
                var cm=CombatManager.Instance;
                if(cm!=null && (cm.IsInProgress || cm.IsStarting)) {
                    listen=true;
                    until=now+200;
                } else if(listen && now>until && !busy && loaded) {
                    listen=false;
                    int n=count;count=0;
                    if(n>0) {
                        MethodBase[] captured=hits;
                        hits=spare ?? new MethodBase[Capacity];
                        spare=null;
                        busy=true;
                        var job=new Thread(delegate() { Merge(captured,n); });
                        job.IsBackground=true;
                        job.Priority=ThreadPriority.BelowNormal;
                        job.Name="Smoother profile";
                        job.Start();
                    }

                }
            } catch(Exception) { Stop(); }
        }

        internal static string[] Prioritize(AdaptiveMap allowed,string[] old,List<string> seenNow) {
            // If a previously known method still had to compile on the game
            // thread, move it forward. Keep dormant mods at the back for later.
            var seen=new HashSet<string>(StringComparer.Ordinal);
            var ordered=new List<string>(Math.Min(old.Length+seenNow.Count,AdaptiveFile.Limit));
            var dormant=new List<string>();
            int bytes=128;
            foreach (var key in seenNow) {
                if (ordered.Count==AdaptiveFile.Limit) break;
                if (key==null || !seen.Add(key) || bytes+key.Length+1>AdaptiveFile.MaxFile) continue;
                ordered.Add(key);
                bytes+=key.Length+1;
            }
            foreach (var key in old) {
                if (ordered.Count==AdaptiveFile.Limit) break;
                if (key==null || !seen.Add(key) || bytes+key.Length+1>AdaptiveFile.MaxFile) continue;
                if (!allowed.ModulesPresent(key)) { dormant.Add(key);continue; }
                ordered.Add(key);
                bytes+=key.Length+1;
            }
            foreach (var key in dormant) {
                if (ordered.Count==AdaptiveFile.Limit) break;
                if (bytes+key.Length+1>AdaptiveFile.MaxFile) continue;
                ordered.Add(key);
                bytes+=key.Length+1;
            }
            if (ordered.Count==old.Length) {
                int i=0;
                while(i<old.Length && ordered[i]==old[i]) i++;
                if (i==old.Length) return old;
            }
            return ordered.ToArray();
        }

        private static void Merge(MethodBase[] buffer,int n) {
            long start=Stopwatch.GetTimestamp();
            try {
                var fresh=new List<string>(n);
                int errors=0;
                for(int j=0;j<n;j++) {
                    if(Diagnostics.IsShuttingDown)return;
                    try {
                        string key=map.Encode(buffer[j]);
                        if(key!=null)fresh.Add(key);
                    } catch(Exception) { errors++; }
                }
                var next=fresh.Count==0 ? previous : Prioritize(map,previous,fresh);
                bool changed=!object.ReferenceEquals(next,previous);
                if(changed) {
                    previous=next;
                    if(!Diagnostics.IsShuttingDown) {
                        if(ModFiles.Current==null)AdaptiveFile.Write(path,previous);
                        else if(!ModFiles.Current.Write(ModFiles.Methods,AdaptiveFile.Encode(previous)))
                            Diagnostics.EnqueueNote("ModStorage JIT save deferred");
                    }
                }
                Diagnostics.EnqueueNote(string.Format(CultureInfo.InvariantCulture,
                    "Adaptive hits={0} observed={1} size={2} skip={3} elapsed={4:F1} changed={5}",n,fresh.Count,previous.Length,errors,Stopwatch.GetElapsedTime(start).TotalMilliseconds,changed));
            } catch(Exception ex) { finish=true;Diagnostics.EnqueueNote("Adaptive update skipped "+ex.GetType().Name); }
            finally {
                Array.Clear(buffer,0,n);
                if(active)spare=buffer;
                busy=false;
            }
        }
    }
}
