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
            if(string.IsNullOrEmpty(path) || !File.Exists(path))return Empty;
            try {
                byte[] data;
                using(var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete)) {
                    long n=input.Length;
                    if(n<=Header.Length+65 || n>MaxFile)return Empty;
                    data=new byte[(int)n];
                    input.ReadExactly(data,0,data.Length);
                }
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

        internal static void Write(string path,string[] keys) {
            var payload=Encoding.ASCII.GetBytes(string.Join("\n",keys)+"\n");
            var prefix=Encoding.ASCII.GetBytes(Header+Convert.ToHexString(SHA256.HashData(payload))+"\n");
            if(payload.Length+prefix.Length>MaxFile || keys.Length>Limit || keys.Length==0)return;
            string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            bool created=false;
            try {
                using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {
                    created=true;
                    stream.Write(prefix,0,prefix.Length);
                    stream.Write(payload,0,payload.Length);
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
                path=Godot.ProjectSettings.GlobalizePath("user://smoother-jit-v1.cache");
                if(!Path.IsPathFullyQualified(path)) { path=null;return; }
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
            previous=available ? AdaptiveFile.Read(path) : Array.Empty<string>();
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

        private static void Merge(MethodBase[] buffer,int n) {
            long start=Stopwatch.GetTimestamp();
            try {
                var seen=new HashSet<string>(previous,StringComparer.Ordinal);
                var fresh=new List<string>();
                int size=128,errors=0;
                for(int j=0;j<n;j++) {
                    if(Diagnostics.IsShuttingDown)return;
                    try {
                        string key=map.Encode(buffer[j]);
                        if(key==null || !seen.Add(key))continue;
                        if(size+key.Length+1>AdaptiveFile.MaxFile || fresh.Count==AdaptiveFile.Limit)break;
                        size+=key.Length+1;
                        fresh.Add(key);
                    } catch(Exception) { errors++; }
                }
                int add=fresh.Count;
                if(add>0) {
                    foreach(var key in previous) {
                        if(size+key.Length+1>AdaptiveFile.MaxFile || fresh.Count==AdaptiveFile.Limit)break;
                        fresh.Add(key);
                        size+=key.Length+1;
                    }
                    previous=fresh.ToArray();
                    if(!Diagnostics.IsShuttingDown)AdaptiveFile.Write(path,previous);
                }
                Diagnostics.EnqueueNote(string.Format(CultureInfo.InvariantCulture,
                    "Adaptive hits={0} new={1} size={2} skip={3} elapsed={4:F1}",n,add,previous.Length,errors,Stopwatch.GetElapsedTime(start).TotalMilliseconds));
            } catch(Exception ex) { finish=true;Diagnostics.EnqueueNote("Adaptive update skipped "+ex.GetType().Name); }
            finally {
                Array.Clear(buffer,0,n);
                if(active)spare=buffer;
                busy=false;
            }
        }
    }
}
