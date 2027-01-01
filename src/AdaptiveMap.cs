using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace Sts2PerfCompatFix {
    // Input is metadata, never a method name, path or assembly to load.
    // A job is one closed type, one MethodDef and optional method type arguments.
    // Type := MVID ':' TypeDef [ '[' type-list ']' ] . Checked on every decode.
    internal sealed class AdaptiveMap {
        internal const int KeyLimit = 1536;
        private const int MaxArgs = 8, MaxDepth = 5, NodeLimit = 24;
        private readonly Dictionary<Guid,Module> modules = new Dictionary<Guid,Module>();

        internal AdaptiveMap(Module[] platform, Module[] mods) {
            Include(platform);
            Include(mods);
        }
        private void Include(Module[] input) {
            if(input == null) return;
            foreach(Module m in input) {
                if(m==null || m.Assembly.IsDynamic || m.Assembly.IsCollectible || m.Assembly==typeof(AdaptiveMap).Assembly)continue;
                Guid id=m.ModuleVersionId;
                if(id==Guid.Empty)continue;
                Module present;
                if(!modules.TryGetValue(id,out present)) modules.Add(id,m);
                else if(present!=m) modules[id]=null;
            }
        }
        private bool Known(Module m) {
            Module value;
            return !m.Assembly.IsDynamic && !m.Assembly.IsCollectible && modules.TryGetValue(m.ModuleVersionId,out value) && value==m;
        }

        // Before issuing a job, reject absent or ambiguous modules throughout a
        // closed signature. This does not resolve types or call mod code.
        internal bool ModulesPresent(string key) {
            if (string.IsNullOrEmpty(key) || key.Length>KeyLimit) return false;
            int at=0;
            do {
                Guid id;
                Module module;
                if (at+40>key.Length || key[at+32]!=':' ||
                    !Guid.TryParseExact(key.AsSpan(at,32),"N".AsSpan(),out id) ||
                    !modules.TryGetValue(id,out module) || module==null) return false;
                at+=40;
                while (at<key.Length && key[at]!='[' && key[at]!=',') at++;
                at++;
            } while (at<key.Length);
            return true;
        }

        internal string[] ForSession(string[] history) {
            var usable=new List<string>(history.Length);
            var unique=new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in history)
                if (ModulesPresent(key) && unique.Add(key)) usable.Add(key);
            return usable.ToArray();
        }

        private static bool Eligible(MethodBase m) {
            if(m==null || m.DeclaringType==null || m.IsAbstract || m.ContainsGenericParameters ||
                m.IsStatic && m is ConstructorInfo || m.IsGenericMethodDefinition ||
                (m.Attributes & MethodAttributes.PinvokeImpl)!=0 ||
                (m.GetMethodImplementationFlags() & (MethodImplAttributes.CodeTypeMask|MethodImplAttributes.InternalCall|MethodImplAttributes.Unmanaged))!=0 ||
                (m.CallingConvention & CallingConventions.VarArgs)!=0) return false;
            return (m is MethodInfo || m.IsConstructor) && (m.MetadataToken >> 24)==6;
        }
        internal string Encode(MethodBase method) {
            if(method==null || method.DeclaringType==null || !Known(method.Module) || !Eligible(method))return null;
            var s=new StringBuilder(150);
            int left=NodeLimit;
            if(!AppendType(s,method.DeclaringType,0,ref left))return null;
            s.Append('#').Append(method.MetadataToken.ToString("X",CultureInfo.InvariantCulture));
            if(method.IsGenericMethod && !AppendArgs(s,method.GetGenericArguments(),0,ref left))return null;
            return s.Length<=KeyLimit?s.ToString():null;
        }
        private bool AppendArgs(StringBuilder s,Type[] args,int depth,ref int left) {
            if(args.Length<1 || args.Length>MaxArgs)return false;
            for(int i=0;i<args.Length;i++) {
                s.Append(i==0?'[':',');
                if(!AppendType(s,args[i],depth+1,ref left))return false;
            }
            s.Append(']');
            return true;
        }
        private bool AppendType(StringBuilder s,Type type,int depth,ref int left) {
            if(depth>MaxDepth || --left<0 || type==null || type.HasElementType || type.ContainsGenericParameters ||
                type.IsFunctionPointer || type.IsGenericParameter || !Known(type.Module) || (type.MetadataToken>>24)!=2 ||
                type==typeof(void) || type.Name=="__Canon")return false;
            s.Append(type.Module.ModuleVersionId.ToString("N")).Append(':').Append(type.MetadataToken.ToString("X",CultureInfo.InvariantCulture));
            return !type.IsConstructedGenericType || AppendArgs(s,type.GetGenericArguments(),depth,ref left);
        }

        private struct Cursor {
            internal string Text;
            internal int At, Left;
            internal bool Take(char expected) {
                if(At==Text.Length || Text[At]!=expected)return false;
                At++;return true;
            }
            internal int Token(int kind) {
                int value=0,start=At;
                while(At<Text.Length && At-start<8) {
                    char c=Text[At];
                    int n=c>='0' && c<='9'?c-'0':c>='A' && c<='F'?c-'A'+10:-1;
                    if(n<0)break;
                    value=(value<<4)|n;
                    At++;
                }
                return At-start==7 && value>>24==kind && (value&0xffffff)>0?value:0;
            }
        }
        private Type[] ReadArgs(ref Cursor c,int depth) {
            if(!c.Take('['))return Type.EmptyTypes;
            var args=new List<Type>(2);
            do {
                if(args.Count>=MaxArgs)return null;
                var item=ReadType(ref c,depth+1);
                if(item==null)return null;
                args.Add(item);
            }while(c.Take(','));
            return c.Take(']')?args.ToArray():null;
        }
        private Type ReadType(ref Cursor c,int depth) {
            Guid id;
            Module mod;
            if(depth>MaxDepth || --c.Left<0 || c.At+40>c.Text.Length ||
                !Guid.TryParseExact(c.Text.AsSpan(c.At,32),"N".AsSpan(),out id) || !modules.TryGetValue(id,out mod) || mod==null)return null;
            c.At+=32;
            if(!c.Take(':'))return null;
            int row=c.Token(2);
            if(row==0)return null;
            Type[] args=ReadArgs(ref c,depth);
            if(args==null)return null;
            var type=mod.ResolveType(row);
            if(type==null || type.Module!=mod || type.MetadataToken!=row || type==typeof(void) || type.Name=="__Canon")return null;
            if(args.Length>0) {
                if(!type.IsGenericTypeDefinition || type.GetGenericArguments().Length!=args.Length)return null;
                type=type.MakeGenericType(args);
            }
            return type.ContainsGenericParameters?null:type;
        }
        internal MethodBase Decode(string key) {
            if(string.IsNullOrEmpty(key) || key.Length>KeyLimit)return null;
            var c=new Cursor { Text=key, Left=NodeLimit };
            Type owner=ReadType(ref c,0);
            if(owner==null || !c.Take('#'))return null;
            int token=c.Token(6);
            if(token==0)return null;
            Type[] args=ReadArgs(ref c,0);
            if(args==null || c.At!=key.Length)return null;
            Module m=owner.Module;
            var method=m.ResolveMethod(token);
            var definition=owner.IsConstructedGenericType?owner.GetGenericTypeDefinition():owner;
            if(method==null || method.Module!=m || method.DeclaringType!=definition || method.MetadataToken!=token)return null;
            if(owner!=definition) method=MethodBase.GetMethodFromHandle(method.MethodHandle,owner.TypeHandle);
            if(args.Length>0) {
                MethodInfo mi=method as MethodInfo;
                if(mi==null || !mi.IsGenericMethodDefinition || mi.GetGenericArguments().Length!=args.Length)return null;
                method=mi.MakeGenericMethod(args);
            }
            return Eligible(method) && method.DeclaringType==owner && method.Module==m && method.MetadataToken==token?method:null;
        }
    }
}
