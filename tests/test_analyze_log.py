import unittest

from tools.analyze_log import summarize


def report(*lines):
    return "\n".join(summarize(lines))


class LogTests(unittest.TestCase):
    def test_legacy_timing_and_phase(self):
        result = report(
            "[PORT] frame rate: game limit 30, display link 30 Hz (refresh 120, pacing on)",
            "[INFO] Restored foreground FPS",
            "[PERF] hitch t=1.5s dt=62ms",
            "[INFO] Preloading 'Combat Room' assets...",
            "[PERF] hitch t=8.9s dt=90ms logic=71.0ms render=9.0ms other=10ms metal+=4ms",
            "[PERF] summary t=15s fps=28 frame p95=34 p99=55,2 max=90ms display=30Hz",
        )
        self.assertIn("refresh 120 Hz | game limit 30 FPS", result)
        self.assertIn("sampled display link 30 Hz | measured 28-28 FPS", result)
        self.assertNotIn("Check foreground FPS", result)
        self.assertIn("p99 55.2 ms", result)
        self.assertLess(result.index("8.9s [combat load]"), result.index("1.5s [unknown]"))
        self.assertIn("Metal 4 ms", result)

    def test_touch_windows_ranked_by_target_budget(self):
        result = report(
            "[PERF] interaction t=15s target=30Hz frames=90 dt=36ms worstAt=5.81s",
            "[PERF] interaction t=15s target=120Hz frames=230 p95=15ms p99=17ms >2x=4 "
            "worstAt=12.02s dt=27.1ms gcPause=3.0ms overflow=1 events=0/1/3",
        )
        self.assertLess(result.index("12.02s at 120 Hz"), result.index("5.81s at 30 Hz"))
        self.assertIn("down/up/drag 0/1/3", result)
        self.assertIn(">2x budget 4/230", result)
        self.assertIn("Logged hitches: 0", result)

    def test_connection_and_file_transfer_are_not_progress_verification(self):
        lines = [
            "[STEAM] connect to PRIVATE failed: PRIVATE",
            "[CLOUD] offline (PRIVATE)",
            "[STEAM] connected to PRIVATE",
            "[CLOUD] logged on as PRIVATE",
            "[CLOUD] sync complete",
        ]
        result = report(*lines)
        self.assertIn("1 opened", result)
        self.assertIn("connect 1", result)
        self.assertIn("file sync complete | last progress check: unconfirmed", result)
        lines.append("[CLOUD] progress verification failed: PRIVATE")
        self.assertIn("verification failed", report(*lines))
        lines.append("[CLOUD] progress verified: profile1")
        self.assertIn("last progress check: verified", report(*lines))
        self.assertNotIn("PRIVATE", report(*lines))

    def test_malformed_and_partial_logs(self):
        result = report("[PERF] hitch dt=12345678901234567ms", "[CLOUD] still offline (PRIVATE)",
                        "[PERF] interaction dt=PRIVATE", "[PERF] summary fps=PRIVATE")
        self.assertIn("Cloud last event: offline", result)
        self.assertIn("Logged hitches: 0", result)
        self.assertNotIn("PRIVATE", result)
        self.assertNotIn("123456789", result)


if __name__ == "__main__":
    unittest.main()
