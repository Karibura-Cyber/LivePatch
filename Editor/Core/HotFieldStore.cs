using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace LivePatch
{
    /// <summary>
    /// Backing storage for instance fields added while the editor is running. An existing object cannot grow, so
    /// each added field gets a small holder class and each object gets one holder, released together with it.
    /// Called from generated patch code; not meant to be used directly.
    /// </summary>
    public static class HotFieldStore
    {
        static class Table<T> where T : class
        {
            public static readonly ConditionalWeakTable<object, T> Map = new ConditionalWeakTable<object, T>();
            public static readonly ConditionalWeakTable<object, T>.CreateValueCallback Create = _ => (T)NewHolder(typeof(T));
        }

        public static T Get<T>(object owner) where T : class
        {
            if (owner == null) throw new NullReferenceException();
            return Table<T>.Map.GetValue(owner, Table<T>.Create);
        }

        internal static bool TryGet<T>(object owner, out object holder) where T : class
        {
            T h; var ok = Table<T>.Map.TryGetValue(owner, out h); holder = h; return ok;
        }

        /// <summary>Runs the field initializer, then applies Unity's rule that serialized strings, lists and classes are never null.</summary>
        internal static object NewHolder(Type t)
        {
            var h = Activator.CreateInstance(t);
            var f = t.GetField("value");
            if (t.IsSerializable && f != null && !f.IsStatic && f.GetValue(h) == null)
            {
                var d = DefaultFor(f.FieldType);
                if (d != null) f.SetValue(h, d);
            }
            return h;
        }

        internal static object DefaultFor(Type t)
        {
            if (t == typeof(string)) return "";
            if (t.IsArray) return t.GetArrayRank() == 1 ? Array.CreateInstance(t.GetElementType(), 0) : null;
            if (t.IsValueType) return Activator.CreateInstance(t);
            if (t.IsAbstract || t.IsInterface || t.ContainsGenericParameters) return null;
            var list = t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>);
            if (!list && (!t.IsSerializable || typeof(IDictionary).IsAssignableFrom(t) || typeof(Delegate).IsAssignableFrom(t))) return null;
            for (var b = t; b != null; b = b.BaseType) if (b.FullName == "UnityEngine.Object") return null;
            return t.GetConstructor(Type.EmptyTypes) == null ? null : Activator.CreateInstance(t);
        }
    }

    /// <summary>What the Inspector needs to know about one added, changed or removed field.</summary>
    internal sealed class HotField
    {
        public Type Owner; public string Name; public HotFieldKind Kind; public bool IsStatic, IsSerialized;
        public Type HolderType; public FieldInfo Value;
        /// <summary>The entry that owns the values, or null when the field physically exists on the object.</summary>
        public HotField Storage;
        Func<object, object> _get; MethodInfo _try;

        public void Bind(Type holder)
        {
            HolderType = holder; Value = holder.GetField("value");
            if (IsStatic) return;
            _get = (Func<object, object>)Delegate.CreateDelegate(typeof(Func<object, object>), typeof(HotFieldStore).GetMethod("Get").MakeGenericMethod(holder));
            _try = typeof(HotFieldStore).GetMethod("TryGet", BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(holder);
        }
        public object Holder(object owner) { return _get(owner); }
        public bool TryHolder(object owner, out object holder)
        {
            var args = new[] { owner, null }; var ok = (bool)_try.Invoke(null, args); holder = args[1]; return ok;
        }
    }
}
