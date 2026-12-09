using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Reflection;
using BepInEx.Logging;
using UnityEngine;
using UnityScope.Inspection;
using UnityScope.Json;
using UnityScope.Server;

namespace UnityScope.Endpoints
{
    // POST /invoke?target=<id|path>&member=<name>[&component=<typeNameSubstring>]
    //              [&action=call|set|get][&arg0=...&arg1=...][&value=...]
    //
    // Scope: primitive args (string, bool, int, float, enum), Unity structs
    // (Vector2/3/4, Quaternion, Color as "x,y,z"), zeroed structs ("default"),
    // scene object refs as "@<instance_id>", dot-path member chains
    // ("ActiveHealthController.Kill"), static methods via target=static.
    // No generics, no ref/out. Gated behind UnityScope:AllowInvoke = true in
    // BepInEx config (router enforces). Every successful invocation is logged.
    internal static class InvokeEndpoint
    {
        public static Response Handle(NameValueCollection q)
        {
            string target = q?["target"];
            string member = q?["member"];
            if (string.IsNullOrEmpty(target) || string.IsNullOrEmpty(member))
                return Response.BadRequest("provide 'target' (id|path) and 'member' (name)");

            string compHint = q?["component"];

            // Static invocation: target=static&component=<type name>&member=<method>&action=call.
            // UnityEngine.Object args are passed as "@<instance_id>" (GameObject) — enough
            // for Object.Instantiate, Object.Destroy and similar engine entry points.
            if (target == "static")
                return DoStaticCall(compHint, member, CollectArgs(q));

            var hits = TransformResolver.Resolve(target);
            if (hits.Count == 0) return Response.NotFound("target");
            var go = hits[0].gameObject;

            string action = (q?["action"] ?? "").ToLowerInvariant();
            var args = CollectArgs(q);
            string value = q?["value"];

            // Pick action when the caller didn't say:
            //   args present       → call
            //   value present only → set
            //   neither            → call (no-arg method) preferred over get
            if (string.IsNullOrEmpty(action))
                action = (args.Count > 0) ? "call" : (value != null ? "set" : "call");

            try
            {
                switch (action)
                {
                    case "call": return DoCall(go, compHint, member, args);
                    case "set":  return DoSet(go, compHint, member, value);
                    case "get":  return DoGet(go, compHint, member);
                    default:     return Response.BadRequest($"unknown action '{action}' (call|set|get)");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"/invoke failed: target={target} member={member}: {ex.Message}");
                return new Response
                {
                    Status = 500,
                    Body = new JsonWriter().BeginObject()
                        .Field("ok", false)
                        .Field("error", ex.Message)
                        .Field("error_type", ex.GetType().FullName)
                    .EndObject().ToString()
                };
            }
        }

        // Members support dot-paths: "ActiveHealthController.FullRestoreBodyPart".
        // Every segment before the last is read as a property/field (public or
        // non-public) on the previous object, starting at each candidate component.
        // The final segment is the method to call / member to get or set.

        private static object ReadMember(object obj, string name)
        {
            var t = obj.GetType();
            const BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            var prop = t.GetProperty(name, bf);
            if (prop != null && prop.CanRead && prop.GetIndexParameters().Length == 0)
                return prop.GetValue(obj, null);
            var field = t.GetField(name, bf);
            if (field != null) return field.GetValue(obj);
            return null;
        }

        // Walks chain segments from root. leaf = final object. failSeg = first
        // segment that resolved to null/missing (null when the walk succeeded).
        private static bool TryResolveChain(object root, string[] chain, out object leaf, out string failSeg)
        {
            leaf = root;
            failSeg = null;
            foreach (var seg in chain)
            {
                if (leaf == null) { failSeg = seg; return false; }
                leaf = ReadMember(leaf, seg);
                if (leaf == null) { failSeg = seg; return false; }
            }
            return true;
        }

        private static string[] ChainOf(string[] segs)
        {
            if (segs.Length <= 1) return new string[0];
            var c = new string[segs.Length - 1];
            for (int i = 0; i < c.Length; i++) c[i] = segs[i];
            return c;
        }

        private static Response DoCall(GameObject go, string compHint, string member, List<string> args)
        {
            var segs = member.Split('.');
            string methodName = segs[segs.Length - 1];
            var chain = ChainOf(segs);
            foreach (var c in CandidateComponents(go, compHint))
            {
                if (!TryResolveChain(c, chain, out object leaf, out _)) continue;
                var m = FindMethod(leaf.GetType(), methodName, args.Count);
                if (m == null) continue;

                object[] coerced = CoerceArgs(m.GetParameters(), args);
                object result = m.Invoke(leaf, coerced);
                Plugin.Log?.LogInfo($"/invoke call {leaf.GetType().FullName}.{methodName}({args.Count} args) on instance {go.GetInstanceID()}");

                return Response.Ok(new JsonWriter().BeginObject()
                    .Field("ok", true)
                    .Field("kind", "method")
                    .Field("target_id", go.GetInstanceID())
                    .Field("component", leaf.GetType().FullName)
                    .Field("member", m.Name)
                    .Field("returned", FormatResult(result, m.ReturnType))
                .EndObject().ToString());
            }
            return MemberNotFound(go, compHint, member, "method");
        }

        private static Response DoSet(GameObject go, string compHint, string member, string value)
        {
            var segs = member.Split('.');
            string last = segs[segs.Length - 1];
            var chain = ChainOf(segs);
            foreach (var c in CandidateComponents(go, compHint))
            {
                if (!TryResolveChain(c, chain, out object leaf, out _)) continue;
                var t = leaf.GetType();
                const BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var prop = t.GetProperty(last, bf);
                if (prop != null && prop.CanWrite)
                {
                    var coerced = Coerce(value, prop.PropertyType);
                    prop.SetValue(leaf, coerced, null);
                    Plugin.Log?.LogInfo($"/invoke set {t.FullName}.{last} = {value} on instance {go.GetInstanceID()}");
                    return SetGetOk(go, leaf, "property", member, FormatResult(coerced, prop.PropertyType));
                }

                var field = t.GetField(last, bf);
                if (field != null)
                {
                    var coerced = Coerce(value, field.FieldType);
                    field.SetValue(leaf, coerced);
                    Plugin.Log?.LogInfo($"/invoke set {t.FullName}.{last} = {value} on instance {go.GetInstanceID()}");
                    return SetGetOk(go, leaf, "field", member, FormatResult(coerced, field.FieldType));
                }
            }
            return MemberNotFound(go, compHint, member, "writable property/field");
        }

        private static Response DoGet(GameObject go, string compHint, string member)
        {
            var segs = member.Split('.');
            string last = segs[segs.Length - 1];
            var chain = ChainOf(segs);
            foreach (var c in CandidateComponents(go, compHint))
            {
                if (!TryResolveChain(c, chain, out object leaf, out _)) continue;
                var t = leaf.GetType();
                const BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var prop = t.GetProperty(last, bf);
                if (prop != null && prop.CanRead)
                    return SetGetOk(go, leaf, "property", member, FormatResult(prop.GetValue(leaf, null), prop.PropertyType));

                var field = t.GetField(last, bf);
                if (field != null)
                    return SetGetOk(go, leaf, "field", member, FormatResult(field.GetValue(leaf), field.FieldType));
            }
            return MemberNotFound(go, compHint, member, "readable property/field");
        }

        private static Response SetGetOk(GameObject go, object c, string kind, string member, string value)
            => Response.Ok(new JsonWriter().BeginObject()
                .Field("ok", true)
                .Field("kind", kind)
                .Field("target_id", go.GetInstanceID())
                .Field("component", c.GetType().FullName)
                .Field("member", member)
                .Field("value", value)
            .EndObject().ToString());

        private static Response MemberNotFound(GameObject go, string compHint, string member, string what)
        {
            var w = new JsonWriter().BeginObject()
                .Field("ok", false)
                .Field("error", $"no {what} '{member}' on any component" + (compHint != null ? $" matching '{compHint}'" : ""))
                .Field("target_id", go.GetInstanceID())
                .Key("components").BeginArray();
            foreach (var c in CandidateComponents(go, compHint))
                w.Value(c.GetType().FullName);
            return new Response { Status = 404, Body = w.EndArray().EndObject().ToString() };
        }

        // The GameObject itself is a candidate first: its methods/properties
        // (SetActive, activeSelf, tag, layer...) are as useful as component members,
        // and Component.name/Component.tag just forward to it anyway.
        private static IEnumerable<object> CandidateComponents(GameObject go, string hint)
        {
            if (string.IsNullOrEmpty(hint) ||
                "GameObject".IndexOf(hint, StringComparison.Ordinal) >= 0)
                yield return go;
            foreach (var c in go.GetComponents<Component>())
            {
                if (c == null) continue;
                if (string.IsNullOrEmpty(hint)) { yield return c; continue; }
                var n = c.GetType().FullName ?? "";
                if (n == hint || n.IndexOf(hint, StringComparison.Ordinal) >= 0) yield return c;
            }
        }

        // --- Static type invocation -------------------------------------------

        private static Response DoStaticCall(string typeName, string member, List<string> args)
        {
            if (string.IsNullOrEmpty(typeName))
                return Response.BadRequest("static calls need component=<type name>, e.g. UnityEngine.Object");
            var t = FindType(typeName);
            if (t == null)
                return Response.NotFound($"type '{typeName}' in any loaded assembly");
            var segs = member.Split('.');
            string methodName = segs[segs.Length - 1];
            var m = FindStaticMethod(t, methodName, args.Count);
            if (m == null)
                return Response.NotFound($"static method '{methodName}({args.Count} args)' on {t.FullName}");
            try
            {
                object[] coerced = CoerceArgs(m.GetParameters(), args);
                object result = m.Invoke(null, coerced);
                Plugin.Log?.LogInfo($"/invoke static {t.FullName}.{methodName}({args.Count} args)");
                return Response.Ok(new JsonWriter().BeginObject()
                    .Field("ok", true)
                    .Field("kind", "static_method")
                    .Field("component", t.FullName)
                    .Field("member", m.Name)
                    .Field("returned", FormatResult(result, m.ReturnType))
                .EndObject().ToString());
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                return new Response { Status = 500, Body = new JsonWriter().BeginObject()
                    .Field("ok", false).Field("error", inner.Message)
                    .Field("error_type", inner.GetType().FullName).EndObject().ToString() };
            }
        }

        private static Type FindType(string name)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var t = asm.GetType(name);
                if (t != null) return t;
            }
            // Fall back to partial match on FullName — "Object" alone is too
            // ambiguous, but "UnityEngine.Obj" should not have to be typed in full.
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    foreach (var t in asm.GetTypes())
                        if (t.FullName != null && t.FullName.IndexOf(name, StringComparison.Ordinal) >= 0)
                            return t;
                }
                catch (ReflectionTypeLoadException) { }
            }
            return null;
        }

        private static MethodInfo FindStaticMethod(Type t, string name, int argCount)
        {
            const BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            foreach (var m in t.GetMethods(bf))
            {
                if (m.Name != name) continue;
                if (m.IsGenericMethodDefinition) continue;
                var ps = m.GetParameters();
                if (ps.Length == argCount) return m;
                if (ps.Length > argCount)
                {
                    bool restOptional = true;
                    for (int i = argCount; i < ps.Length; i++)
                        if (!ps[i].HasDefaultValue) { restOptional = false; break; }
                    if (restOptional) return m;
                }
            }
            return null;
        }

        private static MethodInfo FindMethod(Type t, string name, int argCount)
        {
            // Public instance, then non-public — many Unity event handlers are private.
            foreach (var bf in new[] {
                BindingFlags.Public | BindingFlags.Instance,
                BindingFlags.NonPublic | BindingFlags.Instance })
            {
                foreach (var m in t.GetMethods(bf))
                {
                    if (m.Name != name) continue;
                    if (m.IsGenericMethodDefinition) continue;
                    var ps = m.GetParameters();
                    if (ps.Length == argCount) return m;
                    // Also match when the caller omits trailing optional parameters.
                    if (ps.Length > argCount)
                    {
                        bool restOptional = true;
                        for (int i = argCount; i < ps.Length; i++)
                            if (!ps[i].HasDefaultValue) { restOptional = false; break; }
                        if (restOptional) return m;
                    }
                }
            }
            return null;
        }

        private static List<string> CollectArgs(NameValueCollection q)
        {
            var list = new List<string>();
            for (int i = 0; ; i++)
            {
                var v = q?["arg" + i];
                if (v == null) break;
                list.Add(v);
            }
            return list;
        }

        private static object[] CoerceArgs(ParameterInfo[] parameters, List<string> raw)
        {
            var result = new object[parameters.Length];
            for (int i = 0; i < parameters.Length; i++)
            {
                if (i < raw.Count)
                    result[i] = Coerce(raw[i], parameters[i].ParameterType);
                else if (parameters[i].HasDefaultValue)
                    result[i] = parameters[i].DefaultValue;
                else
                    throw new InvalidOperationException($"missing arg{i} ({parameters[i].Name})");
            }
            return result;
        }

        private static object Coerce(string raw, Type t)
        {
            if (t == typeof(string)) return raw;
            if (t == typeof(bool))   return bool.Parse(raw);
            if (t == typeof(int))    return int.Parse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture);
            if (t == typeof(long))   return long.Parse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture);
            if (t == typeof(float))  return float.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture);
            if (t == typeof(double)) return double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture);
            if (t.IsEnum)            return Enum.Parse(t, raw, ignoreCase: true);
            // Scene object references: "@123456" (or bare id) resolves the GameObject
            // by instance id; component-typed params fetch that component from it.
            if (typeof(UnityEngine.Object).IsAssignableFrom(t))
            {
                var s = (raw ?? "").Trim().TrimStart('@');
                if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int oid))
                    throw new InvalidOperationException($"object args need '@<instance_id>', got '{raw}'");
                var tr = TransformResolver.ByInstanceId(oid);
                if (tr == null) throw new InvalidOperationException($"no GameObject with instance id {oid}");
                if (typeof(Component).IsAssignableFrom(t) && t != typeof(Transform))
                {
                    var comp = tr.GetComponent(t);
                    if (comp != null) return comp;
                }
                if (t.IsInstanceOfType(tr.gameObject)) return tr.gameObject;
                if (t.IsInstanceOfType(tr)) return tr;
                throw new InvalidOperationException($"object {oid} ({tr.name}) has no {t.Name}");
            }
            if (t == typeof(Vector3))
            {
                var f = ParseFloats(raw, 3);
                return new Vector3(f[0], f[1], f[2]);
            }
            if (t == typeof(Vector2))
            {
                var f = ParseFloats(raw, 2);
                return new Vector2(f[0], f[1]);
            }
            if (t == typeof(Vector4) || t == typeof(Quaternion))
            {
                var f = ParseFloats(raw, 4);
                if (t == typeof(Quaternion)) return (object)new Quaternion(f[0], f[1], f[2], f[3]);
                return new Vector4(f[0], f[1], f[2], f[3]);
            }
            if (t == typeof(Color))
            {
                var f = ParseFloats(raw, raw.Split(',').Length >= 4 ? 4 : 3);
                return new Color(f[0], f[1], f[2], f.Length > 3 ? f[3] : 1f);
            }
            // Value types without a dedicated parser: "default" (or empty) constructs
            // the zeroed struct — enough for metadata-only params like DamageInfo.
            // "k=v,k=v" additionally assigns public fields by name.
            if (t.IsValueType && !t.IsPrimitive)
            {
                var instance = Activator.CreateInstance(t);
                var text = (raw ?? "").Trim();
                if (text.Length == 0 || text.Equals("default", StringComparison.OrdinalIgnoreCase))
                    return instance;
                foreach (var pair in text.Split(','))
                {
                    var kv = pair.Split(new[] { '=' }, 2);
                    if (kv.Length != 2) continue;
                    var f = t.GetField(kv[0].Trim(), BindingFlags.Public | BindingFlags.Instance);
                    if (f == null) continue;
                    f.SetValue(instance, Coerce(kv[1].Trim(), f.FieldType));
                }
                return instance;
            }
            throw new InvalidOperationException($"unsupported arg type {t.FullName}");
        }

        // Accepts "x,y,z", "x y z" or Unity's own "(x, y, z)" ToString format.
        private static float[] ParseFloats(string raw, int count)
        {
            var cleaned = (raw ?? "").Trim().Trim('(', ')');
            var parts = cleaned.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < count)
                throw new InvalidOperationException($"need {count} numbers, got {parts.Length} in '{raw}'");
            var f = new float[count];
            for (int i = 0; i < count; i++)
                f[i] = float.Parse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture);
            return f;
        }

        private static string FormatResult(object v, Type t)
        {
            if (t == typeof(void)) return "void";
            if (v == null) return "null";
            if (v is UnityEngine.Object uo)
                return $"{uo.GetType().FullName}#{uo.GetInstanceID()}({uo.name})";
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }
    }
}
