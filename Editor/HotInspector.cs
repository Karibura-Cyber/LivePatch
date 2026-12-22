using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace LivePatch
{
    /// <summary>Default inspector plus hot-added fields. As fallback editors these never replace a project's own custom editors.</summary>
    [CustomEditor(typeof(MonoBehaviour), true, isFallback = true), CanEditMultipleObjects]
    internal sealed class HotMonoBehaviourEditor : HotEditor { }

    [CustomEditor(typeof(ScriptableObject), true, isFallback = true), CanEditMultipleObjects]
    internal sealed class HotScriptableObjectEditor : HotEditor { }

    internal abstract class HotEditor : Editor
    {
#if UNITY_2022_2_OR_NEWER
        public override VisualElement CreateInspectorGUI()
        {
            var root = new VisualElement();
            InspectorElement.FillDefaultInspector(root, serializedObject, this);
            if (target == null || !HotInspector.Any(target.GetType())) return root;
            foreach (var name in HotInspector.Replaced(target.GetType())) { var f = root.Q<PropertyField>("PropertyField:" + name); if (f != null) f.RemoveFromHierarchy(); }
            root.Add(new IMGUIContainer(() => HotInspector.Draw(serializedObject)));
            return root;
        }
#endif
        public override void OnInspectorGUI()
        {
            if (target == null || !HotInspector.Any(target.GetType())) { DrawDefaultInspector(); return; }
            serializedObject.UpdateIfRequiredOrScript();
            var skip = HotInspector.Replaced(target.GetType());
            var p = serializedObject.GetIterator();
            for (var enter = true; p.NextVisible(enter); enter = false)
                if (!skip.Contains(p.name)) using (new EditorGUI.DisabledScope(p.propertyPath == "m_Script")) EditorGUILayout.PropertyField(p, true);
            serializedObject.ApplyModifiedProperties();
            HotInspector.Draw(serializedObject);
        }
    }

    /// <summary>
    /// Draws fields that were added, or whose attributes changed, since the last domain reload. A project's own custom
    /// editor can show them too by calling <c>LivePatch.HotInspector.Draw(serializedObject)</c>.
    /// </summary>
    public static class HotInspector
    {
        internal static bool Any(Type t) { return PatchRuntime.FieldsOf(t).Any(f => !f.IsStatic); }

        /// <summary>Real fields that the default inspector should leave out because they were removed or are redrawn below.</summary>
        internal static HashSet<string> Replaced(Type t) { return new HashSet<string>(PatchRuntime.FieldsOf(t).Where(f => !f.IsStatic).Select(f => f.Name)); }

        public static void Draw(SerializedObject so)
        {
            var targets = so.targetObjects; if (targets.Length == 0 || targets[0] == null) return;
            so.UpdateIfRequiredOrScript();
            foreach (var f in PatchRuntime.FieldsOf(targets[0].GetType()).Where(f => !f.IsStatic && f.IsSerialized && f.Kind != HotFieldKind.Removed).ToArray())
            {
                if (f.Value.IsDefined(typeof(HideInInspector), true)) continue;
                Decorate(f.Value);
                var label = Label(f.Name, f.Value);
                if (f.Storage == null) { var p = so.FindProperty(f.Name); if (p != null) Real(p, label, f.Value); continue; }

                var holders = targets.Where(t => t != null).Select(t => f.Storage.Holder(t)).ToArray(); var field = f.Storage.Value;
                var value = field.GetValue(holders[0]);
                EditorGUI.showMixedValue = holders.Skip(1).Any(h => !Equals(field.GetValue(h), value));
                EditorGUI.BeginChangeCheck();
                value = Value(label, field.FieldType, value, f.Value, targets[0].GetType().Name + "." + f.Name);
                EditorGUI.showMixedValue = false;
                if (!EditorGUI.EndChangeCheck()) continue;
                foreach (var h in holders) field.SetValue(h, value);
                foreach (var t in targets) if (t != null && !Application.isPlaying) EditorUtility.SetDirty(t);
            }
            so.ApplyModifiedProperties();
        }

        static GUIContent Label(string name, FieldInfo f)
        {
            var tip = f == null ? null : f.GetCustomAttribute<TooltipAttribute>();
            return new GUIContent(ObjectNames.NicifyVariableName(name), tip == null ? "" : tip.tooltip);
        }
        static void Decorate(FieldInfo f)
        {
            foreach (var a in f.GetCustomAttributes(true))
            {
                if (a is SpaceAttribute) EditorGUILayout.Space(((SpaceAttribute)a).height);
                if (a is HeaderAttribute) { EditorGUILayout.Space(); EditorGUILayout.LabelField(((HeaderAttribute)a).header, EditorStyles.boldLabel); }
            }
        }

        /// <summary>A field that exists on the object: normal serialization and undo, with its new attributes.</summary>
        static void Real(SerializedProperty p, GUIContent label, FieldInfo attrs)
        {
            var range = attrs.GetCustomAttribute<RangeAttribute>(); var min = attrs.GetCustomAttribute<MinAttribute>();
            if (range != null && p.propertyType == SerializedPropertyType.Float) EditorGUILayout.Slider(p, range.min, range.max, label);
            else if (range != null && p.propertyType == SerializedPropertyType.Integer) EditorGUILayout.IntSlider(p, (int)range.min, (int)range.max, label);
            else if (p.propertyType == SerializedPropertyType.Float || (p.propertyType == SerializedPropertyType.Integer && attrs.FieldType == typeof(int)) || (p.propertyType == SerializedPropertyType.String && Lines(attrs)))
            {
                // PropertyField would still use the drawer of the old attribute here.
                EditorGUI.showMixedValue = p.hasMultipleDifferentValues;
                EditorGUI.BeginChangeCheck();
                if (p.propertyType == SerializedPropertyType.Float) { var v = EditorGUILayout.FloatField(label, p.floatValue); if (EditorGUI.EndChangeCheck()) p.floatValue = min != null ? Mathf.Max(min.min, v) : v; }
                else if (p.propertyType == SerializedPropertyType.Integer) { var v = EditorGUILayout.IntField(label, p.intValue); if (EditorGUI.EndChangeCheck()) p.intValue = min != null ? Mathf.Max((int)min.min, v) : v; }
                else { var v = Text(label, p.stringValue); if (EditorGUI.EndChangeCheck()) p.stringValue = v; }
                EditorGUI.showMixedValue = false;
            }
            else EditorGUILayout.PropertyField(p, label, true);
        }
        static bool Lines(FieldInfo f) { return f != null && (f.IsDefined(typeof(TextAreaAttribute), true) || f.IsDefined(typeof(MultilineAttribute), true)); }
        static string Text(GUIContent label, string v) { EditorGUILayout.LabelField(label); return EditorGUILayout.TextArea(v ?? "", GUILayout.MinHeight(48)); }

        static object Value(GUIContent l, Type t, object v, FieldInfo f, string path)
        {
            var range = f == null ? null : f.GetCustomAttribute<RangeAttribute>(); var min = f == null ? null : f.GetCustomAttribute<MinAttribute>();
            if (t == typeof(float)) { if (range != null) return EditorGUILayout.Slider(l, (float)v, range.min, range.max); var x = EditorGUILayout.FloatField(l, (float)v); return min != null ? Mathf.Max(min.min, x) : x; }
            if (t == typeof(int)) { if (range != null) return EditorGUILayout.IntSlider(l, (int)v, (int)range.min, (int)range.max); var x = EditorGUILayout.IntField(l, (int)v); return min != null ? Mathf.Max((int)min.min, x) : x; }
            if (t == typeof(bool)) return EditorGUILayout.Toggle(l, (bool)v);
            if (t == typeof(string)) return Lines(f) ? Text(l, (string)v) : EditorGUILayout.TextField(l, (string)v ?? "");
            if (t == typeof(double)) return EditorGUILayout.DoubleField(l, (double)v);
            if (t == typeof(long)) return EditorGUILayout.LongField(l, (long)v);
            if (t == typeof(byte)) return (byte)Mathf.Clamp(EditorGUILayout.IntField(l, (byte)v), byte.MinValue, byte.MaxValue);
            if (t == typeof(short)) return (short)Mathf.Clamp(EditorGUILayout.IntField(l, (short)v), short.MinValue, short.MaxValue);
            if (t == typeof(uint)) return (uint)Math.Max(0, Math.Min(uint.MaxValue, EditorGUILayout.LongField(l, (uint)v)));
            if (t.IsEnum) return t.IsDefined(typeof(FlagsAttribute), false) ? EditorGUILayout.EnumFlagsField(l, (Enum)v) : EditorGUILayout.EnumPopup(l, (Enum)v);
            if (t == typeof(Vector2)) return EditorGUILayout.Vector2Field(l, (Vector2)v);
            if (t == typeof(Vector3)) return EditorGUILayout.Vector3Field(l, (Vector3)v);
            if (t == typeof(Vector4)) return EditorGUILayout.Vector4Field(l, (Vector4)v);
            if (t == typeof(Vector2Int)) return EditorGUILayout.Vector2IntField(l, (Vector2Int)v);
            if (t == typeof(Vector3Int)) return EditorGUILayout.Vector3IntField(l, (Vector3Int)v);
            if (t == typeof(Quaternion)) { var e = ((Quaternion)v).eulerAngles; var n = EditorGUILayout.Vector3Field(l, e); return n == e ? v : Quaternion.Euler(n); }
            if (t == typeof(Color)) return EditorGUILayout.ColorField(l, (Color)v);
            if (t == typeof(Color32)) return (Color32)EditorGUILayout.ColorField(l, (Color32)v);
            if (t == typeof(Rect)) return EditorGUILayout.RectField(l, (Rect)v);
            if (t == typeof(Bounds)) return EditorGUILayout.BoundsField(l, (Bounds)v);
            if (t == typeof(AnimationCurve)) return EditorGUILayout.CurveField(l, (AnimationCurve)v ?? new AnimationCurve());
            if (t == typeof(Gradient)) return EditorGUILayout.GradientField(l, (Gradient)v ?? new Gradient());
            if (t == typeof(LayerMask)) { var m = InternalEditorUtility.LayerMaskToConcatenatedLayersMask((LayerMask)v); return (LayerMask)(int)InternalEditorUtility.ConcatenatedLayersMaskToLayerMask(EditorGUILayout.MaskField(l, m, InternalEditorUtility.layers)); }
            if (typeof(Object).IsAssignableFrom(t)) return EditorGUILayout.ObjectField(l, (Object)v, t, true);
            if (t.IsArray && t.GetArrayRank() == 1) return Sequence(l, t, t.GetElementType(), v, f, path);
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>)) return Sequence(l, t, t.GetGenericArguments()[0], v, f, path);
            if (t.IsSerializable && !t.IsPrimitive && !t.IsAbstract) return Nested(l, t, v, path);
            EditorGUILayout.LabelField(l, new GUIContent(v == null ? "null" : v.ToString()));
            return v;
        }

        static bool Fold(GUIContent l, string path)
        {
            var key = "LivePatch.Fold." + path; var was = SessionState.GetBool(key, false); var changed = GUI.changed;
            var open = EditorGUILayout.Foldout(was, l, true); if (open != was) { SessionState.SetBool(key, open); GUI.changed = changed; }
            return open;
        }

        static object Sequence(GUIContent l, Type t, Type element, object v, FieldInfo f, string path)
        {
            if (!Fold(l, path)) return v;
            var items = v == null ? new List<object>() : ((IEnumerable)v).Cast<object>().ToList(); var changed = v == null;
            EditorGUI.indentLevel++;
            EditorGUI.BeginChangeCheck();
            var size = Mathf.Max(0, EditorGUILayout.DelayedIntField("Size", items.Count));
            while (items.Count > size) items.RemoveAt(items.Count - 1);
            while (items.Count < size) items.Add(items.Count > 0 && element.IsValueType ? items[items.Count - 1] : HotFieldStore.DefaultFor(element));
            for (int i = 0; i < items.Count; i++) items[i] = Value(new GUIContent("Element " + i), element, items[i], f, path + "[" + i + "]");
            changed |= EditorGUI.EndChangeCheck();
            EditorGUI.indentLevel--;
            if (!changed) return v;
            if (t.IsArray) { var a = Array.CreateInstance(element, items.Count); for (int i = 0; i < items.Count; i++) a.SetValue(items[i], i); return a; }
            var list = v as IList ?? (IList)Activator.CreateInstance(t); list.Clear(); foreach (var i in items) list.Add(i); return list;
        }

        static object Nested(GUIContent l, Type t, object v, string path)
        {
            if (v == null) v = HotFieldStore.DefaultFor(t);
            if (v == null || !Fold(l, path)) return v;
            EditorGUI.indentLevel++;
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (f.IsNotSerialized || f.IsInitOnly || !(f.IsPublic || f.IsDefined(typeof(SerializeField), true)) || f.IsDefined(typeof(HideInInspector), true)) continue;
                Decorate(f);
                EditorGUI.BeginChangeCheck();
                var x = Value(Label(f.Name, f), f.FieldType, f.GetValue(v), f, path + "." + f.Name);
                if (EditorGUI.EndChangeCheck()) f.SetValue(v, x);
            }
            EditorGUI.indentLevel--;
            return v;
        }
    }
}
