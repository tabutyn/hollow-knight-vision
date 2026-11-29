using System;
using System.IO;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace HollowKnightVisionInputReceiver
{
    internal sealed partial class ReceiverBehaviour
    {
        // World units. Test a padded standing body, leaving only its sole open for floor contact.
        private const float GymSideMargin = .12f, GymMaxWallGap = 1.5f, GymFloorTolerance = .65f;
        private JToken gymGroundStartRequest;
        private JObject gymGroundStart;

        private static float GroundCoordinate(JObject request, string name)
        {
            var token = request[name];
            if (token == null || (token.Type != JTokenType.Float && token.Type != JTokenType.Integer))
                throw new InvalidDataException("Missing numeric groundStart." + name);
            float value = token.Value<float>();
            if (float.IsNaN(value) || float.IsInfinity(value))
                throw new InvalidDataException("Invalid groundStart." + name);
            return value;
        }

        private static Bounds StandingBounds(Rigidbody2D body)
        {
            Bounds? result = null;
            foreach (var collider in body.GetComponentsInChildren<Collider2D>()) {
                if (!collider.enabled || collider.isTrigger || collider.attachedRigidbody != body) continue;
                var bounds = result ?? collider.bounds;
                bounds.Encapsulate(collider.bounds);
                result = bounds;
            }
            if (!result.HasValue || result.Value.size.y <= .1f || result.Value.size.x <= .1f)
                throw new InvalidDataException("No standing Knight collision body.");
            return result.Value;
        }

        private static bool FloorAt(float x, float expected, int terrain, out float y)
        {
            float highest = float.NegativeInfinity;
            foreach (var hit in Physics2D.RaycastAll(new Vector2(x, expected + GymFloorTolerance + .1f),
                         Vector2.down, 2 * GymFloorTolerance + .2f, terrain)) {
                if (!hit.collider.isTrigger && hit.fraction > 0 && hit.normal.y >= .85f
                    && Mathf.Abs(hit.point.y - expected) <= GymFloorTolerance)
                    highest = Mathf.Max(highest, hit.point.y);
            }
            y = highest;
            return !float.IsNegativeInfinity(highest);
        }

        private static bool BodyClear(Rigidbody2D body, Vector2 center, Vector2 size)
        {
            // Include solid breakables and gates as well as terrain, and avoid damage triggers.
            int solidMask = Physics2D.GetLayerCollisionMask(body.gameObject.layer);
            foreach (var c in Physics2D.OverlapBoxAll(center, size, 0)) {
                if (c.attachedRigidbody == body) continue;
                // The Crawlid alert sensor detects the Knight. Its parent owns the damaging body.
                bool alertSensor = c.isTrigger && c.gameObject.layer == LayerMask.NameToLayer("Hero Detector")
                    && c.gameObject.name == "Alert Range New" && c.GetComponent<DamageHero>() == null;
                if ((!c.isTrigger && (solidMask & (1 << c.gameObject.layer)) != 0) ||
                    (!alertSensor && c.GetComponentInParent<DamageHero>() != null)) return false;
            }
            return true;
        }

        private static bool CheckGroundSite(Rigidbody2D body, Bounds bounds, float centerX,
                                            float expectedFloor, int side, out float floor, out float gap)
        {
            int terrain = LayerMask.GetMask("Terrain");
            gap = 0;
            if (!FloorAt(centerX, expectedFloor, terrain, out floor)) return false;
            float support;
            foreach (int sign in new[] {-1, 1}) {
                if (!FloorAt(centerX + sign * bounds.extents.x * .72f, floor, terrain, out support)
                    || Mathf.Abs(support - floor) > .12f) return false;
                floor = Mathf.Max(floor, support);
            }
            const float sole = .06f, headroom = .15f;
            var center = new Vector2(centerX, floor + (bounds.size.y + sole + headroom) * .5f);
            var size = new Vector2(bounds.size.x + 2 * GymSideMargin, bounds.size.y - sole + headroom);
            if (!BodyClear(body, center, size)) return false;
            if (side == 0) return true;
            float nearest = float.PositiveInfinity;
            foreach (var height in new[] {.25f, .65f}) {
                var origin = new Vector2(centerX, floor + bounds.size.y * height);
                foreach (var hit in Physics2D.RaycastAll(origin, Vector2.right * side,
                              bounds.extents.x + GymMaxWallGap, Physics2D.GetLayerCollisionMask(body.gameObject.layer))) {
                    if (hit.collider.isTrigger || hit.rigidbody == body || hit.fraction <= 0 || hit.normal.x * side > -.75f) continue;
                    nearest = Mathf.Min(nearest, hit.distance - bounds.extents.x);
                }
            }
            gap = nearest;
            return gap >= GymSideMargin && gap <= GymMaxWallGap;
        }

        private JObject PlaceAtGymGroundStart(HeroController hero)
        {
            var site = gymGroundStartRequest as JObject;
            if (site == null || gymSeed < 100000 || gymSeed >= 1000000 || practiceRecovery || practiceTablet)
                throw new InvalidDataException("groundStart requires an ordinary private training episode.");
            float x = GroundCoordinate(site, "x"), y = GroundCoordinate(site, "floorY");
            string wall = site.Value<string>("wallSide");
            if (wall != null && wall != "left" && wall != "right") throw new InvalidDataException("Invalid wallSide.");
            int side = wall == null ? 0 : wall == "left" ? -1 : 1;
            var body = hero.GetComponent<Rigidbody2D>();
            if (body == null) throw new InvalidDataException("No Knight rigidbody.");
            var bounds = StandingBounds(body);
            var offset = bounds.center - hero.transform.position;
            // Nearest feasible x wins. A request slightly inside a wall can resolve to its open side.
            for (int i = 0; i <= 24; i++) {
                float targetX = x + ((i + 1) / 2) * .25f * (i % 2 == 0 ? -1 : 1);
                float floor, gap;
                if (!CheckGroundSite(body, bounds, targetX + offset.x, y, side, out floor, out gap)) continue;
                var pos = new Vector3(targetX, floor + bounds.extents.y - offset.y + .08f, hero.transform.position.z);
                hero.transform.position = pos;
                body.position = pos;
                body.linearVelocity = Vector2.zero;
                hero.current_velocity = Vector2.zero;
                hero.cState.onGround = false;
                Physics2D.SyncTransforms();
                var cameras = GameCameras.instance;
                if (cameras != null && cameras.cameraController != null) cameras.cameraController.PositionToHero(true);
                return new JObject { ["requestedX"] = x, ["requestedFloorY"] = y, ["x"] = targetX,
                                     ["floorY"] = floor, ["wallSide"] = wall };
            }
            throw new InvalidDataException("No supported, clear groundStart near (" + x + ", " + y + ") " + wall);
        }

        private void VerifyGymGroundStart(HeroController hero)
        {
            var body = hero.GetComponent<Rigidbody2D>();
            var bounds = StandingBounds(body);
            var wall = gymGroundStart.Value<string>("wallSide");
            float floor, gap;
            if (!CheckGroundSite(body, bounds, bounds.center.x, gymGroundStart.Value<float>("floorY"),
                                wall == null ? 0 : wall == "left" ? -1 : 1, out floor, out gap)
                || Mathf.Abs(bounds.min.y - floor) > .12f
                || Mathf.Abs(hero.transform.position.x - gymGroundStart.Value<float>("x")) > .18f
                || CurrentGymHealth() != 5)
                throw new InvalidDataException("Knight did not settle on clear ground at the requested practice start.");
            gymGroundStart["x"] = hero.transform.position.x;
            gymGroundStart["y"] = hero.transform.position.y;
            gymGroundStart["floorY"] = floor;
            if (wall != null) gymGroundStart["wallGap"] = gap;
            gymGroundStart["bodyClear"] = true;
        }
    }
}
