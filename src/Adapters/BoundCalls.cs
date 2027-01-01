using System;
using System.Reflection;

namespace Sts2PerfCompatFix {
    // Close predeclared generic methods once during registration. The steady-state
    // calls are ordinary typed delegates (including the out parameter of TryGetValue).
    internal static class BoundCalls {
        internal static T Bind<T>(string factory, Type[] types, params object[] args) where T : class {
            try {
                foreach (Type t in types)
                    if (t == null || t.IsValueType || t.ContainsGenericParameters) return null;
                MethodInfo open = typeof(BoundCalls).GetMethod(factory,
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                return open.MakeGenericMethod(types).Invoke(null, args) as T;
            } catch (Exception) { return null; }
        }

        private static Func<object,object> Reference<T,V>(MethodInfo method) where V : class {
            var get = method.CreateDelegate<Func<T,V>>();
            return delegate(object obj) { return get((T)obj); };
        }

        private static Func<object,int> Integer<T>(MethodInfo method) {
            var get = method.CreateDelegate<Func<T,int>>();
            return delegate(object obj) { return get((T)obj); };
        }

        private static Func<object,bool> Boolean<T>(MethodInfo method) {
            var get = method.CreateDelegate<Func<T,bool>>();
            return delegate(object obj) { return get((T)obj); };
        }

        // Works for both a one-argument static action and an open instance method.
        private static Action<object> Apply<T>(MethodInfo method) {
            var apply = method.CreateDelegate<Action<T>>();
            return delegate(object obj) { apply((T)obj); };
        }

        private static Action<string,object,object> State<T,U>(MethodInfo method) {
            if (!method.IsStatic) return null;
            var apply = method.CreateDelegate<Action<string,T,U>>();
            return delegate(string key, object node, object state) { apply(key, (T)node, (U)state); };
        }

        private static Action<object,object> Texture<T,U>(MethodInfo method) {
            if (!method.IsStatic) return null;
            var apply = method.CreateDelegate<Action<T,U>>();
            return delegate(object node, object texture) { apply((T)node, (U)texture); };
        }

        private static Func<ulong,object,object> Binding<T,U>(ConstructorInfo ctor, MethodInfo id, MethodInfo rect) {
            var setId = id.CreateDelegate<Action<T,ulong>>();
            var setTarget = rect.CreateDelegate<Action<T,U>>();
            return delegate(ulong value, object target) {
                T binding = (T)ctor.Invoke(null);
                setId(binding, value);
                setTarget(binding, (U)target);
                return binding;
            };
        }

        private delegate bool Lookup<T,K,V>(T table, K key, out V value);
        private static Func<object,object,bool> Contains<T,K,V>(MethodInfo method) {
            var lookup = method.CreateDelegate<Lookup<T,K,V>>();
            return delegate(object table, object key) {
                V value;
                return lookup((T)table, (K)key, out value);
            };
        }
    }
}
