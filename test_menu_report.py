import unittest

from JointProbe.menu_report import HEADER, report


START = "2026-12-15T10:57:18.3939890Z M2.8b.3 | Build 28.1 | 937cb923 START"
READY = "2026-12-15T10:57:48.0000000Z MENU READY footprint bytes=1048576"
PREFIX = "2026-12-15T10:57:48.0000000Z "
MEM = [HEADER, "1797332238.685 100 100", "1797332269.500 3145728 0",
       "1797332270.001 4194304 100"]


class MenuReportTests(unittest.TestCase):
    def test_latest_launch_only(self):
        result = report([START, READY, PREFIX + "POST MENU observation complete",
                         START.replace("28.1", "29.1"), PREFIX + "private text"])
        self.assertEqual(result["build"], "29.1")
        self.assertFalse(result["menu_ready"])
        self.assertFalse(result["observation_complete"])
        self.assertNotIn("private", str(result))

    def test_interrupted(self):
        result = report([START, READY, PREFIX + "POST MENU +0ms footprint bytes=1048576 sampledHigh=1048576 saveError=False"], MEM)
        self.assertEqual(result["last_post_ms"], 0)
        self.assertFalse(result["observation_complete"])
        self.assertEqual(result["first_2s"]["peak_minus_menu_mib"], 2)
        self.assertEqual(result["first_2s"]["last_native_ms"], 1500)
        self.assertEqual(result["first_2s"]["min_available_mib"], 0)
        self.assertIsNone(result["first_2s"]["managed_peak_mib"])
        self.assertEqual(result["first_60s"]["peak_mib"], 4)

    def test_no_unique_match(self):
        for memory in ([], MEM + MEM, [HEADER, "1797332269.500 100 100"]):
            result = report([START, READY], memory)
            self.assertFalse(result["native_matched"])
            self.assertIsNone(result["first_2s"]["peak_mib"])

    def test_observation(self):
        def sample(ms, size):
            return PREFIX + f"POST MENU +{ms}ms footprint bytes=100 sampledHigh=100 managedBytes={size} saveError=True"
        result = report([START, PREFIX + "BOOT interpreter: skipped PrewarmJit call (verified)",
                         READY, PREFIX + "MENU fpsLimit=60 restoring 30",
                         PREFIX + "RENDER mode=Viewport fpsLimit=30 msaa=Disabled",
                         sample(0, 1048576), sample(100, 3145728), sample(60001, 4194304),
                         PREFIX + "POST MENU observation complete"])
        self.assertTrue(result["jit_skip_verified"])
        self.assertTrue(result["save_error_seen"])
        self.assertTrue(result["observation_complete"])
        self.assertEqual(result["fps_limits"], [30])
        self.assertEqual(result["first_2s"]["managed_peak_minus_first_mib"], 2)

    def test_invalid(self):
        with self.assertRaises(ValueError):
            report([READY])

    def test_independent_samples_during_frame_stall(self):
        trace = PREFIX + "MENU TRACE +150ms footprint bytes=3145728 managedBytes=1048576 "
        result = report([START, READY, trace + "state=3 atlases=4/9 modelMask=5",
                         trace + "unavailable=MissingFieldException"])
        self.assertEqual(result["first_2s"]["managed_count"], 0)
        self.assertEqual(result["background_samples"][0]["model_mask"], 5)
        self.assertEqual(result["background_samples"][0]["managed_mib"], 1)
        self.assertIsNone(result["background_samples"][1]["atlases"])
        self.assertFalse(result["observation_complete"])

    def test_atlas_before_ready(self):
        result = report([START, PREFIX + "ATLAS STAGE card_atlas ms=23 before=1048576 after=3145728 managedBytes=1048576",
                         PREFIX + "ATLAS STAGE fallback private details"])
        self.assertEqual(result["atlas_status"], "fallback")
        self.assertEqual(result["atlas_steps"][0]["delta_mib"], 2)
        self.assertNotIn("private", str(result))
        self.assertFalse(result["menu_ready"])

    def test_draw_pause_and_resume_no_private_path(self):
        result = report([START, READY, PREFIX+"DRAW mode=hold bytes=1048576",
                         PREFIX+"FRAME tick=1 pre=0 post=0 requests=34 last=res://private/path",
                         PREFIX+"ENGINE SAMPLE texture=2097152 buffer=1048576 static=0 resources=14",
                         "2026-12-15T10:57:51.0000000Z DRAW resume bytes=2097152"])
        self.assertEqual(result["draw_mode"], "hold")
        self.assertEqual(result["resume_ms"], 3000)
        self.assertEqual(result["frames"][0]["requests"], 34)
        self.assertEqual(result["engine"][0]["texture_mib"], 2)
        self.assertNotIn("private", str(result))

    def test_correlated_device_counters(self):
        result = report([START, READY], [*MEM[:3], "ENGINE 1797332269.500 1048576 -1 -1",
                                         MEM[3], "ENGINE 1797332270.001 2097152 0 1048576"])
        self.assertEqual(result["device"][0]["ms"], 1500)
        self.assertIsNone(result["device"][0]["audio_mib"])
        self.assertEqual(result["device"][1]["audio_mib"], 0)
        self.assertEqual(result["device"][1]["metal_mib"], 2)
        self.assertEqual(result["first_2s"]["native_count"], 1)

    def test_act_and_collection_windows(self):
        r = report([START, READY, PREFIX+"MAP open=True act=0 floor=1",
                    PREFIX.replace("48.000", "49.600")+"PLAY gapMs=45 floor=33 actIndex=2",
                    PREFIX.replace("48.000", "49.700")+"ROOM request=combat act=2 floor=33",
                    PREFIX.replace("48.000", "49.750")+"ROOM recovery=exit act=0 floor=1 majorDelta=1 heapDelta=-20 availableDelta=5",
                    PREFIX.replace("48.000", "49.800")+"ROOM recovery=combat act=2 floor=33 majorDelta=1 heapDelta=-40 availableDelta=30",
                    PREFIX.replace("48.000", "49.900")+"ROOM allocation act=2 floor=33 ms=10000 main=200 observer=15"],
                   [*MEM, "ENGINE 1797332270.001 2097152 0 1048576"])
        first, last = r["acts"]
        self.assertEqual(first["min_available_bytes"], 0)
        self.assertEqual(first["heap_delta_bytes"], -20)
        self.assertEqual((last["act"], last["max_floor"], last["peak_metal_mib"]), (3, 33, 2))
        self.assertEqual((last["requests"], last["observed_major"], last["heap_delta_bytes"]), (1, 1, -40))
        self.assertEqual(last["observer_bytes"], 15)

    def test_vm_and_map_samples(self):
        result = report([START, READY, PREFIX.replace("48.000", "49.500")+"MAP open=True PRIVATE"],
                        [*MEM[:3], "VM 1797332269.500 3145728 2097152 1048576 0",
                         "ENGINE 1797332269.500 1048576 -1 -1", MEM[3]])
        entry, low = result["boundaries"]
        self.assertEqual((entry["stage"], entry["metal_mib"], entry["internal_mib"]), ("map-open", 1, 2))
        self.assertEqual(low["available_bytes"], 0)
        self.assertNotIn("PRIVATE", str(result))

    def test_interrupted_draw_hold(self):
        result = report([START, READY, PREFIX+"DRAW mode=hold bytes=1048576"],
                        [*MEM, "ENGINE 1797332270.002 10 11 12"])
        self.assertIsNone(result["resume_ms"])
        self.assertEqual(result["device"], [])

    def test_menu_particle_budget(self):
        r = report([START, PREFIX+"WARM cache verified", PREFIX+"DRAW early hold bytes=12",
                    PREFIX+"PARTICLE live count=3 total=950", READY, PREFIX+"DRAW first complete us=13450"])
        self.assertEqual(r["estimated_steps"], 950)
        self.assertEqual(r["menu_emitters"], 3)
        self.assertEqual(r["first_draw_ms"], 13.45)
        self.assertTrue(r["early_hold"])
        self.assertEqual(r["warmup"], "cache verified")
