using System.Collections.Specialized;
using System.Globalization;
using UnityEngine;
using UnityScope.Json;
using UnityScope.Server;

namespace UnityScope.Endpoints
{
    // GET /raycast[?dist=200][&hits=5][&ox=..&oy=..&oz=..&dx=..&dy=..&dz=..]
    // Casts a ray forward from the main camera (or a custom origin/direction) and
    // reports what it hits: instance id, path, distance, point, collider info.
    // Runs on the main thread via the router dispatcher.
    internal static class RaycastEndpoint
    {
        public static Response Handle(NameValueCollection q)
        {
            float dist = ParseFloat(q?["dist"], 200f);
            int maxHits = (int)ParseFloat(q?["hits"], 5f);
            if (maxHits < 1) maxHits = 1;
            if (maxHits > 32) maxHits = 32;

            Vector3 origin;
            Vector3 dir;
            bool customOrigin = q?["ox"] != null && q?["dx"] != null;
            if (customOrigin)
            {
                origin = new Vector3(ParseFloat(q?["ox"], 0), ParseFloat(q?["oy"], 0), ParseFloat(q?["oz"], 0));
                dir = new Vector3(ParseFloat(q?["dx"], 0), ParseFloat(q?["dy"], 0), ParseFloat(q?["dz"], 1)).normalized;
            }
            else
            {
                var cam = Camera.main;
                if (cam == null)
                {
                    foreach (var c in UnityEngine.Object.FindObjectsOfType<Camera>())
                        if (c.enabled && (cam == null || c.depth > cam.depth)) cam = c;
                }
                if (cam == null) return Response.NotFound("no active camera");
                origin = cam.transform.position;
                dir = cam.transform.forward;
            }

            var w = new JsonWriter().BeginObject()
                .Key("origin").BeginObject()
                    .Field("x", origin.x).Field("y", origin.y).Field("z", origin.z)
                .EndObject()
                .Key("direction").BeginObject()
                    .Field("x", dir.x).Field("y", dir.y).Field("z", dir.z)
                .EndObject()
                .Field("dist", dist)
                .Key("hits").BeginArray();

            var hits = Physics.RaycastAll(origin, dir, dist);
            System.Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
            int n = 0;
            foreach (var h in hits)
            {
                if (n >= maxHits) break;
                var go = h.collider.gameObject;
                w.BeginObject()
                    .Field("instance_id", go.GetInstanceID())
                    .Field("name", go.name)
                    .Field("path", BuildPath(go.transform))
                    .Field("distance", h.distance)
                    .Field("collider", h.collider.GetType().Name)
                    .Field("is_trigger", h.collider.isTrigger)
                    .Field("layer", go.layer)
                    .Key("point").BeginObject()
                        .Field("x", h.point.x).Field("y", h.point.y).Field("z", h.point.z)
                    .EndObject()
                .EndObject();
                n++;
            }

            return Response.Ok(w.EndArray()
                .Field("hit_count", n)
                .EndObject().ToString());
        }

        private static string BuildPath(Transform t)
        {
            var parts = new System.Collections.Generic.List<string>();
            while (t != null) { parts.Add(t.gameObject.name); t = t.parent; }
            parts.Reverse();
            return "/" + string.Join("/", parts);
        }

        private static float ParseFloat(string s, float def)
            => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : def;
    }
}
