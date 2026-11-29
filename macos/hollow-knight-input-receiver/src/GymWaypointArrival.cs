using System;
using System.IO;
using Newtonsoft.Json.Linq;

namespace HollowKnightVisionInputReceiver
{
    // This request lives for one action repeat. It never changes buttons or advances the policy.
    internal sealed class GymWaypointArrival
    {
        private readonly string id, scene;
        private readonly double x, y;
        private readonly int radius;
        private JObject contact;

        internal static GymWaypointArrival Parse(JToken value)
        {
            if (value == null) return null;
            var obj = value as JObject;
            if (obj == null || obj["id"]?.Type != JTokenType.String || obj["scene"]?.Type != JTokenType.String ||
                !Coordinate(obj["x"]) || !Coordinate(obj["y"]) || obj["radiusPx"]?.Type != JTokenType.Integer)
                throw new InvalidDataException("Invalid waypointArrival.");
            return new GymWaypointArrival(obj);
        }

        private GymWaypointArrival(JObject obj)
        {
            id = (string)obj["id"]; scene = (string)obj["scene"];
            x = (double)obj["x"]; y = (double)obj["y"]; radius = (int)obj["radiusPx"];
            if (String.IsNullOrWhiteSpace(id) || String.IsNullOrWhiteSpace(scene) || radius < 1 || radius > 64)
                throw new InvalidDataException("Invalid waypoint identifier, scene or arrival radius.");
        }

        private static bool Coordinate(JToken t)
        {
            return t != null && (t.Type == JTokenType.Float || t.Type == JTokenType.Integer) &&
                Math.Abs((double)t) <= 1000000;
        }

        internal bool Pending { get { return contact == null; } }
        internal JObject Receipt { get { return new JObject { ["id"] = id, ["contact"] = contact }; } }

        internal void Observe(GroundTruthTelemetry sample, int tick, int health, bool playing)
        {
            var hero = sample.Actors?.Hero;
            if (!Pending || !playing || health <= 0 || !sample.HeroAvailable || !sample.CameraAvailable ||
                !sample.Grounded || sample.SceneName != scene || hero == null || !(hero.Height > 0) ||
                !(hero.Width > 0) || sample.ProjectionPixelWidth != 640 || sample.ProjectionPixelHeight != 360)
                return;
            double sx = sample.PixelsPerWorldUnitX, sy = sample.PixelsPerWorldUnitY;
            if (!(sx > 0 && sy > 0)) return;
            // The Atlas uses the projected transform pivot, one measured actor height above its feet.
            double fx = sample.CameraX * sx - 320 + hero.ScreenX;
            double fy = sample.CameraY * sy - 180 + hero.ScreenY - hero.Height;
            double tx = x * sx, ty = y * sy;
            if (!(Math.Abs(fx) < 1e8 && Math.Abs(fy) < 1e8 && Math.Abs(tx) < 1e8 && Math.Abs(ty) < 1e8)) return;
            int feetX = Round(fx), feetY = Round(fy), targetX = Round(tx), targetY = Round(ty);
            int distance = Math.Abs(feetX - targetX) + Math.Abs(feetY - targetY);
            if (distance <= radius)
                contact = new JObject { ["tick"] = tick, ["feetXpx"] = feetX, ["feetYpx"] = feetY,
                    ["targetXpx"] = targetX, ["targetYpx"] = targetY, ["distancePx"] = distance };
        }

        private static int Round(double n) { return (int)Math.Round(n, MidpointRounding.AwayFromZero); }
    }
}
