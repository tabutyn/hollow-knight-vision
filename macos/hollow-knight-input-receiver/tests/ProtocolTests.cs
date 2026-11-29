using System;
using System.Collections.Generic;
using InControl;

namespace HollowKnightVisionInputReceiver
{
    // Kept dependency-free so it can run before Unity/mod-loader setup.
    internal static class ProtocolTests
    {
        private static void TestGymRequestSharing()
        {
            int reads = 0, deletes = 0;
            var inbox = new GymRequestInbox(path => {
                if (++reads == 1) throw new System.IO.IOException("sharing violation", unchecked((int)0x80070020));
                return "step-" + reads;
            }, path => {
                if (++deletes == 1) throw new System.IO.IOException("lock violation", unchecked((int)0x80070021));
            });
            Assert("locked read cannot issue controls", inbox.Take("request") == null && deletes == 0);
            Assert("locked delete cannot issue controls", inbox.Take("request") == null);
            Assert("retry claims the original bytes exactly once", inbox.Take("request") == "step-2" && reads == 2);
            Assert("next step reads fresh bytes", inbox.Take("request") == "step-3");
            var bad = new GymRequestInbox(path => { throw new System.IO.IOException("disk error"); }, path => {});
            bool propagated = false;
            try { bad.Take("request"); } catch (System.IO.IOException) { propagated = true; }
            Assert("unrelated IO errors propagate", propagated);
        }

        private static void TestWaypointContact()
        {
            var target = Newtonsoft.Json.Linq.JObject.Parse("{id:'pin',scene:'Tutorial_01',x:-0.525,y:5,radiusPx:5}");
            var arrival = GymWaypointArrival.Parse(target);
            var actor = new HackerActorState { Width = 10, Height = 27, ScreenX = 317, ScreenY = 307 };
            var frame = new GroundTruthTelemetry { Actors = new HackerActorTelemetry { Hero = actor },
                HeroAvailable = true, CameraAvailable = true, Grounded = true, SceneName = "Tutorial_01",
                PixelsPerWorldUnitX = 20, PixelsPerWorldUnitY = 20, ProjectionPixelWidth = 640, ProjectionPixelHeight = 360 };
            arrival.Observe(frame, 1416, 5, true); // (-3,100), target (-11,100).
            Assert("outside at first boundary", arrival.Pending);
            actor.ScreenX = 314;
            frame.Grounded = false; arrival.Observe(frame, 1417, 5, true);
            frame.Grounded = true; arrival.Observe(frame, 1417, 0, true);
            frame.SceneName = "Town"; arrival.Observe(frame, 1417, 5, true);
            frame.SceneName = "Tutorial_01"; arrival.Observe(frame, 1417, 5, false);
            Assert("contact requires live, grounded Knight in requested playing scene", arrival.Pending);
            arrival.Observe(frame, 1418, 5, true);
            actor.ScreenX = 309; arrival.Observe(frame, 1419, 5, true);
            actor.ScreenX = 320; arrival.Observe(frame, 1422, 5, true);
            var hit = arrival.Receipt["contact"];
            Assert("first grounded contact survives an outside boundary", (int)hit["tick"] == 1418 &&
                (int)hit["feetXpx"] == -6 && (int)hit["targetXpx"] == -11 && (int)hit["distancePx"] == 5);
            Assert("next action has a fresh latch", GymWaypointArrival.Parse(target).Pending);
            Assert("ordinary requests have no receipt", GymWaypointArrival.Parse(null) == null);
        }

        private static int Main()
        {
            Assert("owned paused boundary", CheckpointCapturePolicy.OwnsPausedBoundary(true, 0f, "a", "a"));
            Assert("foreign pause rejected", !CheckpointCapturePolicy.OwnsPausedBoundary(true, 0f, "a", "b"));
            Assert("game running rejected", !CheckpointCapturePolicy.OwnsPausedBoundary(true, 1f, "a", "a"));
            Assert("game's own pause rejected", !CheckpointCapturePolicy.OwnsPausedBoundary(false, 0f, "a", "a"));
            Assert("missing pause owner rejected", !CheckpointCapturePolicy.OwnsPausedBoundary(true, 0f, null, null));
            InputSnapshot snapshot;
            Assert("valid snapshot", InputSnapshot.TryParse("{\"version\":1,\"type\":\"state\",\"sessionID\":\"test\",\"sequence\":9,\"enabled\":true,\"heldButtons\":33}", out snapshot));
            Assert("snapshot fields", snapshot.Session == "test" && snapshot.Sequence == 9 && snapshot.Enabled);
            Assert("left and Z bitset", (snapshot.Buttons & VisionButtons.Left) != 0 && (snapshot.Buttons & VisionButtons.ActionZ) != 0);
            Assert("down bit", (VisionButtons.Down & (VisionButtons)4) != 0);
            Assert("up bit", (VisionButtons.Up & (VisionButtons)8) != 0);
            Assert("inventory bit", (VisionButtons.Inventory & (VisionButtons)128) != 0);
            Assert("pause menu bit", (VisionButtons.PauseMenu & (VisionButtons)256) != 0);
            var abilities = VisionButtons.QuickCast | VisionButtons.Dash | VisionButtons.SuperDash | VisionButtons.DreamNail;
            Assert("ability bits shared with the Mac sender", (int)abilities == (512 | 1024 | 2048 | 4096));
            Assert("aim and extended abilities survive normalization", InputSnapshot.Normalize(abilities | VisionButtons.Up) == (abilities | VisionButtons.Up));
            Assert("version rejected", !InputSnapshot.TryParse("{\"version\":2,\"type\":\"state\"}", out snapshot));
            Assert("negative sequence rejected", !InputSnapshot.TryParse("{\"version\":1,\"type\":\"state\",\"sessionID\":\"x\",\"sequence\":-1,\"enabled\":true,\"heldButtons\":0}", out snapshot));
            var ack = InputSnapshot.Ack("test", 9, true, VisionButtons.Right | VisionButtons.ActionX);
            Assert("ack", ack.Contains("\"ack\"") && ack.Contains("\"appliedButtons\":66") && ack.Contains("\"enabled\":true"));
            Assert("enabled neutral ack", InputSnapshot.Ack("test", 10, true, VisionButtons.None).Contains("\"enabled\":true"));
            Assert("disabled ack", InputSnapshot.Ack("test", 11, false, VisionButtons.ActionX).Contains("\"appliedButtons\":0"));
            Assert("opposite directions neutral", InputSnapshot.Normalize(VisionButtons.Left | VisionButtons.Right | VisionButtons.ActionA) == VisionButtons.ActionA);
            TestWaypointContact();
            TestGymRequestSharing();
            TestHeartbeatCoalescingAndTapDelivery();
            TestWatchdogAndDisconnectPriority();
            TestNewSessionInitialNeutralIsDelivered();
            TestBoundedAcknowledgements();
            TestCommitAcknowledgementGate();
            TestSkillControlsOnVirtualDevice();
            TestCapabilityAndPauseProtocol();
            TestPauseDisconnectPriority();
            TestPointerProtocolAndQueue();
            TestCheckpointProtocolAndQueue();
            TestPlayerPoseProtocolAndQueue();
            TestPlayerOpsProtocolAndQueue();
            TestRoomResetClearsOnlyRoomObstaclesAndGeo();
            ReceiverBehaviour.TestEnemyOutcomes();
            TestGroundTruthProtocol();
            var blue = new BlueHealthTracker();
            blue.Observe(true, 1, 0, 1, 1UL); blue.Observe(true, 1, 2, 1, 1UL); blue.Observe(true, 1, 2, 1, 1UL);
            blue.Observe(true, 1, 1, 1, 1UL); blue.Observe(true, 1, 2, 1, 1UL);
            Assert("blue gains only", blue.Gained == 3);
            blue.Observe(false, 1, 0, 1, 1UL); blue.Observe(true, 1, 4, 1, 1UL);
            blue.Observe(true, 2, 7, 1, 1UL); blue.ResetBaseline(); blue.Observe(true, 2, 9, 1, 1UL);
            blue.Observe(true, 2, 11, 1, 2UL);
            blue.Observe(true, 2, 12, 2, 2UL);
            Assert("blue boundaries do not reward restoration", blue.Gained == 3);
            TestControlledFrames();
            Console.WriteLine("Protocol and receiver-state tests passed");
            return 0;
        }

        private static void TestControlledFrames()
        {
            var pose = new Newtonsoft.Json.Linq.JObject { ["version"] = 2, ["type"] = "playerPose", ["sessionID"] = "test", ["sequence"] = 1,
                ["sceneName"] = "room", ["heroX"] = 1, ["heroY"] = 2, ["heroZ"] = 0, ["velocityX"] = 3, ["velocityY"] = 0,
                ["facingRight"] = true, ["grounded"] = true };
            var v = new Newtonsoft.Json.Linq.JObject { ["version"] = 2, ["type"] = "controlledFrame", ["sessionID"] = "test",
                ["commandID"] = Guid.NewGuid().ToString(), ["sequence"] = 1, ["kind"] = "advance", ["deltaSeconds"] = 1.0/30,
                ["heldButtons"] = 2, ["pose"] = pose };
            ControlledFrameRequest request;
            Assert("controlled frame parses", ControlledFrameRequest.TryParse(v.ToString(), out request));
            var queue = new ControlledFrameQueue();
            Assert("first frame queued", queue.Accept(request));
            Assert("duplicate frame refused", !queue.Accept(request));
            ControlledFrameRequest taken;
            Assert("exactly one frame taken", queue.TryTake(out taken) && !queue.TryTake(out taken));
            Assert("old frame refused after consume", !queue.Accept(request));
            v["sequence"] = 2; pose["sequence"] = 2; v["pose"] = pose;
            Assert("second frame parses", ControlledFrameRequest.TryParse(v.ToString(), out request));
            Assert("second frame queued", queue.Accept(request));
            v["sequence"] = 3; pose["sequence"] = 3; v["pose"] = pose;
            Assert("third frame parses", ControlledFrameRequest.TryParse(v.ToString(), out request));
            Assert("busy frame refused", !queue.Accept(request));
            v["kind"] = "end"; v.Remove("pose");
            Assert("cleanup parses without pose", ControlledFrameRequest.TryParse(v.ToString(), out request));
            Assert("cleanup cancels queued frame", queue.Accept(request) && queue.TryTake(out taken) && taken.End);
            queue.Clear(); Assert("reconnect forgets old sequence", queue.Accept(request));
            v["kind"] = "advance"; v["pose"] = pose; v["deltaSeconds"] = .1;
            Assert("oversized tick rejected", !ControlledFrameRequest.TryParse(v.ToString(), out request));
            v["deltaSeconds"] = 1.0/30; v["heldButtons"] = 1024;
            Assert("invalid keys rejected", !ControlledFrameRequest.TryParse(v.ToString(), out request));
            v["heldButtons"] = 0; pose["sessionID"] = "foreign"; v["pose"] = pose;
            Assert("foreign pose rejected", !ControlledFrameRequest.TryParse(v.ToString(), out request));
        }

        internal static void Assert(string name, bool value)
        {
            if (!value) throw new InvalidOperationException("Protocol assertion failed: " + name);
        }

        private static InputSnapshot State(long sequence, bool enabled, VisionButtons buttons)
        {
            return new InputSnapshot { Session = "test", Sequence = sequence, Enabled = enabled, Buttons = buttons };
        }

        private static void TestHeartbeatCoalescingAndTapDelivery()
        {
            var states = new InputStateQueue();
            Assert("initial state", states.Accept(State(0, true, VisionButtons.Right), 100));
            for (var sequence = 1; sequence <= 100; sequence++) Assert("heartbeat accepted", states.Accept(State(sequence, true, VisionButtons.Right), 100 + sequence));
            Assert("heartbeats do not queue", states.PendingTransitions == 1);

            InputSnapshot ignored;
            Assert("take hold", states.TryTake(out ignored) && ignored.Buttons == VisionButtons.Right);
            var sequenceNumber = 101L;
            for (var cycle = 0; cycle < 100; cycle++) {
                Assert("tap press accepted", states.Accept(State(sequenceNumber++, true, VisionButtons.ActionX), sequenceNumber));
                Assert("tap release accepted", states.Accept(State(sequenceNumber++, true, VisionButtons.None), sequenceNumber));
            }
            var presses = 0;
            var releases = 0;
            while (states.TryTake(out ignored)) {
                if ((ignored.Buttons & VisionButtons.ActionX) != 0) presses++;
                if (ignored.Enabled && ignored.Buttons == VisionButtons.None) releases++;
            }
            Assert("all bounded tap edges survive", presses == 100 && releases == 100);
        }

        private static void TestWatchdogAndDisconnectPriority()
        {
            var states = new InputStateQueue();
            states.Accept(State(0, true, VisionButtons.Left), 1000);
            Assert("fresh stream does not expire", !states.ExpireIfStale(1249, 250));
            Assert("monotonic watchdog expires", states.ExpireIfStale(1251, 250));
            InputSnapshot neutral;
            Assert("watchdog neutral wins", states.TryTake(out neutral) && !neutral.Enabled && neutral.Buttons == VisionButtons.None);

            states.Accept(State(1, true, VisionButtons.ActionZ), 2000);
            states.Disconnect();
            Assert("disconnect neutral wins", states.TryTake(out neutral) && !neutral.Enabled && neutral.Buttons == VisionButtons.None);
        }

        private static void TestNewSessionInitialNeutralIsDelivered()
        {
            var states = new InputStateQueue();
            var oldNeutral = new InputSnapshot { Session = "old", Sequence = 0, Enabled = false, Buttons = VisionButtons.None };
            var newNeutral = new InputSnapshot { Session = "new", Sequence = 0, Enabled = false, Buttons = VisionButtons.None };
            Assert("old session initial neutral accepted", states.Accept(oldNeutral, 100));
            InputSnapshot delivered;
            Assert("old initial neutral delivered", states.TryTake(out delivered) && delivered.Session == "old" && delivered.Sequence == 0);

            // This used to coalesce with the old disconnected neutral state,
            // leaving a new Vision session permanently waiting for its ACK.
            states.Disconnect();
            Assert("new session initial neutral accepted", states.Accept(newNeutral, 200));
            Assert("new session initial neutral delivered", states.TryTake(out delivered)
                && delivered.Session == "new" && delivered.Sequence == 0
                && !delivered.Enabled && delivered.Buttons == VisionButtons.None);
        }

        private static void TestBoundedAcknowledgements()
        {
            var acknowledgements = new AckQueue();
            for (var value = 0; value < AckQueue.MaxPending + 20; value++) acknowledgements.Enqueue(value.ToString());
            Assert("slow reader queue bounded", acknowledgements.Count == AckQueue.MaxPending);
            string first;
            Assert("slow reader drops oldest", acknowledgements.TryTake(out first) && first == "20");
        }

        private static void TestCommitAcknowledgementGate()
        {
            var gate = new CommitAckGate();
            string session;
            long sequence;
            bool enabled;
            VisionButtons buttons;
            gate.Set("test", 10, true, VisionButtons.ActionX);
            Assert("new state acknowledges after commit", gate.TryTake(out session, out sequence, out enabled, out buttons) && session == "test" && sequence == 10 && enabled && buttons == VisionButtons.ActionX);
            Assert("unchanged updates do not duplicate ack", !gate.TryTake(out session, out sequence, out enabled, out buttons));
            Assert("many unchanged updates do not duplicate ack", !gate.TryTake(out session, out sequence, out enabled, out buttons) && !gate.TryTake(out session, out sequence, out enabled, out buttons));
            gate.Set("test", 11, true, VisionButtons.None);
            Assert("next transition acknowledges once", gate.TryTake(out session, out sequence, out enabled, out buttons) && sequence == 11 && enabled && buttons == VisionButtons.None);
            Assert("next transition stops after one ack", !gate.TryTake(out session, out sequence, out enabled, out buttons));
        }

        private static void TestSkillControlsOnVirtualDevice()
        {
            var device = new VisionInputDevice();
            var bindings = new (VisionButtons Button, InputControlType Control)[] {
                (VisionButtons.QuickCast, InputControlType.Button22),
                (VisionButtons.Dash, InputControlType.Button23),
                (VisionButtons.SuperDash, InputControlType.Button24),
                (VisionButtons.DreamNail, InputControlType.Button25)
            };
            var sequence = 1;
            foreach (var binding in bindings) {
                Assert("private skill control registered", device.RegisteredControls.Contains(binding.Control));
                device.SetState("test", sequence, true, binding.Button | VisionButtons.ActionX);
                device.Update((ulong)sequence++, .02f);
                Assert("skill chord keeps attack and exactly one private control",
                    device.HeldControls.SetEquals(new[] { InputControlType.Action3, binding.Control }));
                device.SetState("test", sequence, true, VisionButtons.ActionX);
                device.Update((ulong)sequence++, .02f);
                Assert("skill release preserves held attack", device.HeldControls.SetEquals(new[] { InputControlType.Action3 }));
            }
            device.SetState("test", sequence, false, VisionButtons.Dash | VisionButtons.ActionX);
            device.Update((ulong)sequence, .02f);
            Assert("disabled device releases all controls", device.HeldControls.Count == 0);
            Console.WriteLine("PASS receiver virtual device commits and releases each private skill control");
        }

        private static void TestRoomResetClearsOnlyRoomObstaclesAndGeo()
        {
            const string room = "Tutorial_01";
            const string elsewhere = "Town";
            var data = new SceneData();
            var localRock = new GeoRockState { sceneName = room };
            var nearbyRock = new GeoRockState { sceneName = elsewhere };
            data.geoRocks.AddRange(new[] { localRock, nearbyRock });
            var discovered = State(room, "lore plaque");
            var nearbyGate = State(elsewhere, "BREAK_WALL", true);
            var mapProgress = State(room, "map progress");
            var nearbyCache = State(elsewhere, "reset int");
            data.persistentBoolItems.AddRange(new[] {
                State(room, "respawning enemy", true), State(room, "BREAK_WALL"),
                State(room, "reset bool"), discovered, nearbyGate
            });
            data.persistentIntItems.AddRange(new[] {
                State(room, "respawning counter", true), State(room, "collapse-floor"),
                State(room, "reset int"), mapProgress, nearbyCache
            });
            var obstacleBools = new HashSet<string>(StringComparer.Ordinal) { "reset bool" };
            var obstacleInts = new HashSet<string>(StringComparer.Ordinal) { "reset int" };
            for (var pass = 0; pass < 2; pass++) {
                RoomResetProgress.Clear(data, room, obstacleBools, obstacleInts);
                Assert("room reset clears only the current room geo rocks",
                    data.geoRocks.Count == 1 && data.geoRocks[0] == nearbyRock);
                Assert("room reset preserves unrelated and other-room bool state",
                    data.persistentBoolItems.Count == 2 && data.persistentBoolItems[0] == discovered
                    && data.persistentBoolItems[1] == nearbyGate);
                Assert("room reset preserves unrelated and other-room int state",
                    data.persistentIntItems.Count == 2 && data.persistentIntItems[0] == mapProgress
                    && data.persistentIntItems[1] == nearbyCache);
            }
            Assert("an empty persistence ID is not a barrier", !RoomResetProgress.BarrierName(null)
                && !RoomResetProgress.BarrierName(""));
            Console.WriteLine("PASS receiver room reset clears local barriers, enemies and geo progress selectively");

            PersistentItemState State(string scene, string id, bool semiPersistent = false) =>
                new PersistentItemState { sceneName = scene, id = id, semiPersistent = semiPersistent };
        }

        private static void TestCapabilityAndPauseProtocol()
        {
            CapabilityRequest capability;
            Assert("capability request", CapabilityRequest.TryParse("{\"version\":2,\"type\":\"hello\",\"sessionID\":\"test\"}", out capability));
            Assert("marker defaults off", !capability.RenderFrameMarker);
            Assert("marker opt in", CapabilityRequest.TryParse("{\"version\":2,\"type\":\"hello\",\"sessionID\":\"test\",\"renderFrameMarker\":true}", out capability) && capability.RenderFrameMarker);
            var capabilityAck = CapabilityRequest.Ack(capability.Session);
            Assert("capability ack advertises pause", capabilityAck.Contains("\"pause-lease-v1\"") && capabilityAck.Contains("\"pauseLeaseMilliseconds\":2000"));
            Assert("capability ack advertises menu shortcuts", capabilityAck.Contains("\"menu-shortcuts-v1\""));
            Assert("capability ack advertises pointer input", capabilityAck.Contains("\"pointer-events-v1\""));
            Assert("capability ack advertises player checkpoints", capabilityAck.Contains("\"player-checkpoint-v1\""));
            Assert("capability ack advertises player pose playback", capabilityAck.Contains("\"player-pose-playback-v1\""));
            Assert("capability ack advertises ground truth", capabilityAck.Contains("\"ground-truth-telemetry-v1\""));
            Assert("capability ack advertises player ops", capabilityAck.Contains("\"player-ops-v1\""));

            PauseRequest pause;
            Assert("pause request", PauseRequest.TryParse("{\"version\":2,\"type\":\"pause\",\"sessionID\":\"test\",\"commandID\":\"one\",\"leaseMilliseconds\":9000}", out pause));
            Assert("pause lease capped", pause.Kind == PauseCommandKind.Pause && pause.LeaseMilliseconds == 2000);
            Assert("pause ack", PauseRequest.Ack(pause, true).Contains("\"pauseAck\"") && PauseRequest.Ack(pause, true).Contains("\"paused\":true"));
            Assert("zero lease rejected", !PauseRequest.TryParse("{\"version\":2,\"type\":\"pause\",\"sessionID\":\"test\",\"commandID\":\"bad\",\"leaseMilliseconds\":0}", out pause));
            Assert("old control protocol rejected", !CapabilityRequest.TryParse("{\"version\":1,\"type\":\"hello\",\"sessionID\":\"test\"}", out capability));
        }

        private static void TestPauseDisconnectPriority()
        {
            var queue = new PauseRequestQueue();
            PauseRequest pause;
            Assert("parse pause for queue", PauseRequest.TryParse("{\"version\":2,\"type\":\"pause\",\"sessionID\":\"test\",\"commandID\":\"one\",\"leaseMilliseconds\":2000}", out pause));
            queue.Accept(pause);
            queue.Disconnect("test");
            Assert("disconnect replaces pending pause", queue.Count == 1);
            queue.Disconnect(null);
            Assert("new connection setup preserves forced resume", queue.Count == 1);
            PauseRequest release;
            Assert("disconnect queues forced resume", queue.TryTake(out release) && release.IsDisconnect && release.Kind == PauseCommandKind.Resume);

            queue.Accept(pause);
            PauseRequest resume;
            Assert("parse resume", PauseRequest.TryParse("{\"version\":2,\"type\":\"resume\",\"sessionID\":\"test\",\"commandID\":\"two\"}", out resume));
            queue.Accept(resume);
            Assert("resume replaces queued renewals", queue.Count == 1 && queue.TryTake(out release) && release.Kind == PauseCommandKind.Resume);
        }

        private static void TestPointerProtocolAndQueue()
        {
            PointerRequest pointer;
            Assert("pointer request", PointerRequest.TryParse("{\"version\":2,\"type\":\"pointer\",\"sessionID\":\"test\",\"sequence\":3,\"kind\":\"moved\",\"normalizedX\":0.25,\"normalizedY\":0.75,\"clickCount\":1}", out pointer));
            Assert("pointer coordinates", pointer.Sequence == 3 && pointer.NormalizedX == 0.25 && pointer.NormalizedY == 0.75);
            Assert("pointer bounds", !PointerRequest.TryParse("{\"version\":2,\"type\":\"pointer\",\"sessionID\":\"test\",\"sequence\":4,\"kind\":\"moved\",\"normalizedX\":2,\"normalizedY\":0.5}", out pointer));

            var queue = new PointerRequestQueue();
            Assert("pointer down parse", PointerRequest.TryParse("{\"version\":2,\"type\":\"pointer\",\"sessionID\":\"test\",\"sequence\":5,\"kind\":\"leftDown\",\"normalizedX\":0.5,\"normalizedY\":0.5}", out pointer));
            Assert("pointer down queued", queue.Accept(pointer));
            Assert("stale pointer rejected", !queue.Accept(pointer));
            queue.Disconnect("test");
            PointerRequest disconnected;
            Assert("disconnect replaces pointer edges", queue.Count == 1 && queue.TryTake(out disconnected) && disconnected.IsDisconnect);
        }

        private static void TestCheckpointProtocolAndQueue()
        {
            CheckpointRequest request;
            Assert("capture checkpoint request", CheckpointRequest.TryParse(
                "{\"version\":2,\"type\":\"captureCheckpoint\",\"sessionID\":\"test\",\"commandID\":\"one\"}",
                out request));
            Assert("capture checkpoint kind", request.Kind == CheckpointCommandKind.Capture
                && request.Checkpoint == null);

            const string checkpoint = "{\"sceneName\":\"Crossroads_01\",\"entryGateName\":\"left1\",\"heroX\":10.5,\"heroY\":4.25,\"heroZ\":0,\"velocityX\":0,\"velocityY\":0,\"facingRight\":true,\"grounded\":true,\"cameraX\":11,\"cameraY\":6,\"cameraZ\":-38.1,\"cameraTargetX\":11,\"cameraTargetY\":6,\"cameraTargetZ\":0}";
            Assert("restore checkpoint request", CheckpointRequest.TryParse(
                "{\"version\":2,\"type\":\"restoreCheckpoint\",\"sessionID\":\"test\",\"commandID\":\"two\",\"checkpoint\":" + checkpoint + "}",
                out request));
            Assert("restore checkpoint fields", request.Kind == CheckpointCommandKind.Restore
                && request.Checkpoint.SceneName == "Crossroads_01"
                && request.Checkpoint.EntryGateName == "left1"
                && request.Checkpoint.HeroX == 10.5
                && request.Checkpoint.FacingRight);
            Assert("restore requires checkpoint", !CheckpointRequest.TryParse(
                "{\"version\":2,\"type\":\"restoreCheckpoint\",\"sessionID\":\"test\",\"commandID\":\"bad\"}",
                out request));

            var saved = Newtonsoft.Json.Linq.JObject.Parse(checkpoint);
            var masks = Newtonsoft.Json.Linq.JArray.Parse("[{\"objectPath\":\"Secret[0]\",\"fsmName\":\"unmasker\",\"stateName\":\"Fade\",\"enabled\":true,\"active\":true,\"booleans\":{},\"floats\":{},\"sprites\":[{\"objectPath\":\"Secret[0]\",\"alpha\":0.25,\"enabled\":true,\"active\":true}]}]");
            saved["sceneMasks"] = masks;
            PlayerCheckpoint withMasks;
            Assert("room masks parse", PlayerCheckpoint.TryParse(saved, out withMasks));
            Assert("room mask alpha survives checkpoint round trip", Newtonsoft.Json.Linq.JToken.DeepEquals(withMasks.ToJson()["sceneMasks"], masks));
            masks[0]["sprites"][0]["alpha"] = 1.1;
            Assert("invalid mask alpha rejected", !PlayerCheckpoint.TryParse(saved, out withMasks));
            masks[0]["sprites"][0]["alpha"] = 0;
            masks.Add(masks[0].DeepClone());
            Assert("duplicate mask identity rejected", !PlayerCheckpoint.TryParse(saved, out withMasks));
            masks.RemoveAt(1); masks[0]["fsmName"] = "arbitrary-game-fsm";
            Assert("unrelated state machines rejected", !PlayerCheckpoint.TryParse(saved, out withMasks));
            saved.Remove("sceneMasks");
            Assert("legacy mask state remains absent", PlayerCheckpoint.TryParse(saved, out withMasks) && withMasks.SceneMasks == null);

            var queue = new CheckpointRequestQueue();
            Assert("capture reparsed", CheckpointRequest.TryParse(
                "{\"version\":2,\"type\":\"captureCheckpoint\",\"sessionID\":\"test\",\"commandID\":\"three\"}",
                out request));
            Assert("checkpoint queued", queue.Accept(request) && queue.Count == 1);
            queue.Disconnect();
            Assert("disconnect clears checkpoint", queue.Count == 0);

            var ackCheckpoint = new PlayerCheckpoint {
                SceneName = "Crossroads_01", EntryGateName = "left1",
                HeroX = 10.5, HeroY = 4.25,
                CameraZ = -38.1, Grounded = true, FacingRight = true
            };
            var ack = CheckpointRequest.Ack(request, true, ackCheckpoint, null);
            Assert("checkpoint ack", ack.Contains("\"captureCheckpointAck\"")
                && ack.Contains("\"accepted\":true") && ack.Contains("\"Crossroads_01\"")
                && ack.Contains("\"entryGateName\":\"left1\""));
        }

        private static void TestGroundTruthProtocol()
        {
            var telemetry = new GroundTruthTelemetry {
                Sequence = 7, UnityFrame = 99, UnityRealtime = 12.5,
                SceneName = "Tutorial_01", HeroAvailable = true,
                HeroX = 36.25, HeroY = 11.5, Grounded = true,
                CameraAvailable = true, CameraX = 37.25, CameraY = 14.1,
                OrthographicSize = 480, PixelsPerWorldUnitX = 57.6,
                PixelsPerWorldUnitY = 57.6, HeroScreenX = 1000, HeroScreenY = 420,
                ProjectionPixelWidth = 1920, ProjectionPixelHeight = 1080,
                ScreenWidth = 1920, ScreenHeight = 1080
            };
            telemetry.BlueHealthEpoch = "blue-epoch";
            telemetry.BlueHealthGained = 3;
            var json = telemetry.ToJson("test");
            var blue = Newtonsoft.Json.Linq.JObject.Parse(json)["blueHealthOutcomes"];
            Assert("blue health telemetry", blue.Value<string>("epoch") == "blue-epoch" && blue.Value<int>("gained") == 3);
            Assert("ground truth type", json.Contains("\"type\":\"groundTruth\""));
            Assert("ground truth scene", json.Contains("\"sceneName\":\"Tutorial_01\""));
            Assert("ground truth camera", json.Contains("\"cameraX\":37.25"));
            Assert("ground truth projection", json.Contains("\"pixelsPerWorldUnitY\":57.6")
                && json.Contains("\"projectionPixelHeight\":1080"));
            Assert("Gym telemetry omits live Atlas state", !json.Contains("\"atlasGameplayActive\""));
            telemetry.AtlasGameplayActive = false;
            Assert("live telemetry reports non-gameplay", telemetry.ToJson("test").Contains("\"atlasGameplayActive\":false"));
            telemetry.AtlasGameplayActive = true;
            Assert("live telemetry reports gameplay", telemetry.ToJson("test").Contains("\"atlasGameplayActive\":true"));
            telemetry.Actors = new HackerActorTelemetry {
                Hero = new HackerActorState { ID = 1, Name = "Knight", ScreenX = 1000, ScreenY = 420, Width = 20, Height = 40 }
            };
            telemetry.Actors.OutcomeEpoch = "room-epoch";
            telemetry.Actors.EnemyKills = 1;
            telemetry.Actors.EnemyDamage = 5;
            telemetry.Actors.Enemies.Add(new HackerActorState { ID = 2, Name = "Crawler", ScreenX = 1100, ScreenY = 400, Width = 30, Height = 20 });
            telemetry.Actors.LifebloodCocoons.Add(new HackerActorState { ID = 4, Name = "Health Cocoon", ScreenX = 320, ScreenY = 180 });
            telemetry.Actors.GeoCaches.Add(new HackerActorState { ID = 3, Name = "Geo Rock", ScreenX = 800, ScreenY = 250 });
            var actors = Newtonsoft.Json.Linq.JObject.Parse(telemetry.ToJson("test"))["actors"];
            Assert("nail outcomes are cumulative", actors["enemyOutcomes"].Value<int>("kills") == 1 &&
                actors["enemyOutcomes"].Value<int>("damage") == 5 && actors["enemyOutcomes"].Value<string>("epoch") == "room-epoch");
            Assert("actor telemetry version", actors.Value<int>("version") == 1);
            Assert("independent cocoon position", actors["lifebloodCocoons"][0].Value<double>("screenX") == 320);
            telemetry.Actors.LifebloodCocoons.Clear();
            Assert("no visible cocoon", !Newtonsoft.Json.Linq.JObject.Parse(telemetry.ToJson("test"))["actors"]["lifebloodCocoons"].HasValues);
            Assert("geo cache position", actors["geoCaches"][0].Value<double>("screenX") == 800);
            Assert("actor telemetry hero", actors["hero"].Value<double>("screenX") == 1000);
            Assert("actor telemetry enemy", actors["enemies"][0].Value<string>("name") == "Crawler");
            Assert("actor capability negotiated", CapabilityRequest.Ack("test").Contains("hacker-actor-telemetry-v1"));
        }

        private static void TestPlayerOpsProtocolAndQueue()
        {
            PlayerOpsRequest request;
            const string state = "{\"maxHealth\":9,\"health\":4,\"lifebloodSeed\":3,\"mana\":120,\"extraManaSlots\":1,\"geo\":4567,\"invincible\":false}";
            Assert("player ops query", PlayerOpsRequest.TryParse(
                "{\"version\":2,\"type\":\"playerOps\",\"sessionID\":\"test\",\"commandID\":\"one\",\"operation\":\"query\"}", out request)
                && request.Kind == PlayerOpsKind.Query);
            Assert("player ops apply", PlayerOpsRequest.TryParse(
                "{\"version\":2,\"type\":\"playerOps\",\"sessionID\":\"test\",\"commandID\":\"two\",\"operation\":\"apply\",\"state\":" + state + "}", out request)
                && request.State.Health == 4 && request.State.Mana == 120
                && !request.State.Invincible);
            Assert("legacy player ops defaults invincibility off", PlayerOpsRequest.TryParse(
                "{\"version\":2,\"type\":\"playerOps\",\"sessionID\":\"test\",\"commandID\":\"legacy\",\"operation\":\"apply\",\"state\":" + state.Replace(",\"invincible\":false", "") + "}", out request)
                && !request.State.Invincible);
            Assert("player ops rejects invalid health", !PlayerOpsRequest.TryParse(
                "{\"version\":2,\"type\":\"playerOps\",\"sessionID\":\"test\",\"commandID\":\"bad\",\"operation\":\"apply\",\"state\":" + state.Replace("\"health\":4", "\"health\":10") + "}", out request));
            Assert("room reset parsed", PlayerOpsRequest.TryParse(
                "{\"version\":2,\"type\":\"playerOps\",\"sessionID\":\"test\",\"commandID\":\"reset\",\"operation\":\"resetRoom\"}", out request)
                && request.Kind == PlayerOpsKind.ResetRoom);
            var entrance = new PlayerCheckpoint { SceneName = "Tutorial_01", Grounded = true,
                HeroX = 34.5, HeroY = 11.41, CameraX = 35, CameraTargetX = 36, FacingRight = true, EntryGateName = "top1" };
            var entrances = new RoomEntrances();
            entrances.Remember(entrance);
            entrances.Remember(new PlayerCheckpoint { SceneName = "Tutorial_01", Grounded = true, HeroX = 113.7 });
            PlayerCheckpoint remembered;
            Assert("room re-entry preserves its first entrance", entrances.TryGet("Tutorial_01", out remembered) && remembered == entrance);
            entrances.Remember(new PlayerCheckpoint { SceneName = "Other", Grounded = true, HeroX = 5 });
            Assert("room entrances are independent", entrances.TryGet("Other", out remembered) && remembered.HeroX == 5);
            entrances.Clear();
            Assert("room entrances clear for another save", !entrances.TryGet("Tutorial_01", out remembered));
            var returnFromTown = new PlayerCheckpoint { SceneName = "Tutorial_01", Grounded = true,
                HeroX = 113.7, HeroY = 9.4, CameraX = 114, CameraY = 10, EntryGateName = "right1" };
            entrances.Remember(returnFromTown);
            Assert("King's Pass uses fresh-game spawn after returning from Town",
                entrances.TryGet("Tutorial_01", out remembered) && remembered.HeroX == 34.5
                && remembered.HeroY == 11.41 && remembered.EntryGateName == "top1" && remembered.FacingRight);
            var current = new PlayerCheckpoint { SceneName = "Tutorial_01", HeroX = 113.7, HeroY = 9.4,
                VelocityX = 8, VelocityY = -3, OpenedTown = true };
            Assert("room reset uses entrance position, camera and zero momentum", current.UseRoomEntrance(entrance)
                && current.HeroX == 34.5 && current.HeroY == 11.41 && current.CameraX == 35 && current.CameraTargetX == 36
                && current.VelocityX == 0 && current.VelocityY == 0 && current.Grounded && current.FacingRight
                && current.EntryGateName == "top1" && current.OpenedTown == true);
            entrance.SceneName = "Town";
            Assert("room reset rejects another room entrance", !current.UseRoomEntrance(entrance) && current.HeroX == 34.5);
            request.ResetScene = "Tutorial_01";
            Assert("room reset confirmed only on success", PlayerOpsRequest.Ack(request, true, null, null, null).Contains("Tutorial_01")
                && !PlayerOpsRequest.Ack(request, false, null, null, "failed").Contains("resetScene"));
            Assert("player ops restore enemies", PlayerOpsRequest.TryParse(
                "{\"version\":2,\"type\":\"playerOps\",\"sessionID\":\"test\",\"commandID\":\"three\",\"operation\":\"restoreEnemies\"}", out request)
                && request.Kind == PlayerOpsKind.RestoreEnemies);
            var queue = new PlayerOpsRequestQueue();
            Assert("player ops queued", queue.Accept(request) && queue.Count == 1);
            var ack = PlayerOpsRequest.Ack(request, true, null, 3, null);
            Assert("player ops ack", ack.Contains("\"playerOpsAck\"")
                && ack.Contains("\"enemiesRestored\":3"));
        }

        private static void TestPlayerPoseProtocolAndQueue()
        {
            PlayerPoseRequest pose;
            const string json = "{\"version\":2,\"type\":\"playerPose\",\"sessionID\":\"test\",\"sequence\":7,\"sceneName\":\"Tutorial_01\",\"heroX\":36.25,\"heroY\":11.5,\"heroZ\":0.004,\"velocityX\":-2,\"velocityY\":0,\"facingRight\":false,\"grounded\":true}";
            Assert("player pose request", PlayerPoseRequest.TryParse(json, out pose));
            Assert("player pose fields", pose.Sequence == 7 && pose.SceneName == "Tutorial_01"
                && pose.HeroX == 36.25 && pose.VelocityX == -2 && !pose.FacingRight);
            Assert("player pose rejects nonfinite coordinates", !PlayerPoseRequest.TryParse(
                json.Replace("36.25", "1e999"), out pose));

            var queue = new PlayerPoseRequestQueue();
            Assert("first player pose reparsed", PlayerPoseRequest.TryParse(json, out pose));
            Assert("player pose queued", queue.Accept(pose) && queue.Count == 1);
            PlayerPoseRequest newer;
            Assert("newer player pose parsed", PlayerPoseRequest.TryParse(
                json.Replace("\"sequence\":7", "\"sequence\":8").Replace("36.25", "37.5"),
                out newer));
            Assert("newest player pose replaces old", queue.Accept(newer) && queue.Count == 1);
            PlayerPoseRequest delivered;
            Assert("newest player pose delivered", queue.TryTake(out delivered)
                && delivered.Sequence == 8 && delivered.HeroX == 37.5);
            Assert("stale player pose rejected", !queue.Accept(pose));
            queue.Disconnect();
            Assert("disconnect clears player pose", queue.Count == 0);
        }

    }
}
