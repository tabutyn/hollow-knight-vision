import unittest

from hacker_gym import waypoint_contact


class WaypointReceiptTests(unittest.TestCase):
    target = dict(id="first", radiusPx=5)
    hit = dict(tick=1418, feetXpx=100, feetYpx=60, targetXpx=103, targetYpx=61, distancePx=4)

    def frame(self, contact):
        return dict(ticks=1422, waypointArrival=dict(id="first", contact=contact))

    def test_contact_between_decisions(self):
        self.assertEqual(waypoint_contact(self.frame(self.hit), self.target, 1416), self.hit)
        self.assertIsNone(waypoint_contact(self.frame(None), self.target, 1416))

    def test_wrong_target_old_tick_bad_geometry_and_unsupported_receiver(self):
        for frame in (dict(ticks=1422), dict(ticks=1422, waypointArrival=dict(id="other", contact=self.hit)),
                      self.frame(dict(self.hit, tick=1416)), self.frame(dict(self.hit, tick=1423)),
                      self.frame(dict(self.hit, distancePx=2)), self.frame(dict(self.hit, feetXpx=95, distancePx=9))):
            with self.subTest(frame=frame), self.assertRaises(RuntimeError):
                waypoint_contact(frame, self.target, 1416)
