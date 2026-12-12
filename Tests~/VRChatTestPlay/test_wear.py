"""Offline checks for the Windows SDK menu controller. No window input."""

import importlib.util
import unittest
from pathlib import Path
from unittest.mock import Mock

script = Path(__file__).resolve().parents[2] / "Editor/Python~/test_play.py"
spec = importlib.util.spec_from_file_location("test_play", script)
wear = importlib.util.module_from_spec(spec)
spec.loader.exec_module(wear)


def log_line(line):
    return "2026.12.12 18:00:03 Debug      -  [Behaviour] " + line + "\r\n"


class WearTests(unittest.TestCase):
    def test_tracking_panels(self):
        image = wear.Image.new("RGB", (1280, 800))
        image.paste("gray", (640, 0, 1280, 800))
        with self.assertRaisesRegex(RuntimeError, "not detected"):
            wear.tracking_view(image, "both")
        image.putpixel((6, 795), (0, 255, 255))
        image.putpixel((19, 795), (255, 0, 255))
        image.putpixel((320, 400), (255, 0, 0))
        with self.assertRaisesRegex(RuntimeError, "blank"):
            wear.tracking_view(image, "both")
        self.assertEqual(wear.tracking_view(image, "body").size, (640, 788))
        image.putpixel((960, 400), (0, 255, 0))
        self.assertEqual(
            wear.tracking_view(image, "face").getpixel((320, 400)), (0, 255, 0)
        )
        self.assertEqual(wear.tracking_view(image, "both").size, (1280, 788))

    def test_remote_camera_requires_remote_marker_and_distinct_players(self):
        im = wear.Image.new("RGB", (1280, 800))
        im.putpixel((6, 795), (0, 255, 255))
        im.putpixel((19, 795), (255, 255, 0))
        im.putpixel((300, 300), (255, 255, 255))
        with self.assertRaisesRegex(RuntimeError, "not detected"):
            wear.tracking_view(im, "body")
        self.assertEqual(wear.tracking_view(im, "body", remote=True).size, (640, 788))
        client = Mock()
        client.camera_ids.return_value = (1, 1)
        with self.assertRaisesRegex(RuntimeError, "local player"):
            wear.Client.capture_remote(client, "body")
        client.capture.return_value = im
        client.camera_ids.side_effect = [(2, 1), (2, 3)]
        with self.assertRaisesRegex(RuntimeError, "changed"):
            wear.Client.capture_remote(client, "body")
        client.save_image.assert_not_called()

    def test_world_change_stops_input(self):
        local = log_line("Entering Room: Local Test")
        self.assertTrue(wear.in_local_room(local))
        for line in (
            "Entering Room: Other",
            "OnLeftRoom",
            "Left room",
            "OnJoinRoomFailed",
            "Beginning room transition",
        ):
            self.assertFalse(wear.in_local_room(local + log_line(line)))

    def test_nonlocal_profiles_are_excluded(self):
        proc = Mock()
        proc.name.return_value = "VRChat.exe"
        for url in (
            "vrchat://launch?id=wrld_example",
            "--url=create?name=BuildAndRun&url=https://example.com/world.vrcw",
        ):
            proc.cmdline.return_value = ["VRChat.exe", "--no-vr", url]
            self.assertFalse(wear.local_session(proc))

    def test_echo_preview_and_failed_load_are_not_worn(self):
        for line in (
            "Loading Avatar Data:local:sdk_A",
            "Unpacking Avatar (SDK: A by )",
            "Trying to change to an inaccessible avatar: avtr_123",
        ):
            self.assertIsNone(wear.last_load(log_line(line)))

    def test_requires_local_initialization_after_latest_switch(self):
        start = log_line("Switching User to avatar SDK: Sample")
        ready = log_line("Initialize ThreePoint Avatar VRCPlayer[Local] 1 True 8")
        self.assertIsNone(wear.last_load(ready + start))
        self.assertIsNone(wear.last_load(start + ready.replace("[Local]", "[Remote]")))
        self.assertEqual(wear.last_load(start + ready), "local:sdk_Sample")
        self.assertIsNone(
            wear.last_load(start + ready + log_line("Switching User to avatar Other"))
        )

    def test_report_uses_only_last_room_and_switch(self):
        old = log_line("Switching User to avatar SDK: A") + log_line(
            "Avatar has 9 colliders."
        )
        self.assertIsNone(wear.last_load(old + log_line("Entering Room: Local Test")))
        current = log_line("Switching User to avatar SDK: B") + log_line(
            "Initialize Limb Avatar VRCPlayer[Local] 1 True 1"
        )
        warning = log_line(
            "Avatar Expression Parameter 'Hat' duplicate definition, New definition will be ignored and original type 'Bool' will be used."
        )
        report = wear.load_report(old + current + warning * 2, "B")
        self.assertEqual(
            report["duplicateParameters"], [{"name": "Hat", "keptType": "Bool"}]
        )
        self.assertIsNone(report["colliderWarningCount"])
        self.assertFalse(wear.load_report(old + current, "A")["initialized"])

    def test_id_echo_does_not_confirm_a_switch(self):
        client = wear.Client.__new__(wear.Client)
        client.check = Mock(
            return_value=log_line(
                "Trying to change to an inaccessible avatar: avtr_example"
            )
        )
        client.query = Mock(return_value={"VALUE": ["local:sdk_A"]})
        result = client.inspect("A", [], 0)
        self.assertTrue(result["oscIdMatches"])
        self.assertFalse(result["confirmed"])

    def test_marker_presence_and_sampling(self):
        client = wear.Client.__new__(wear.Client)
        client.check = Mock(
            return_value=log_line("Switching User to avatar SDK: A")
            + log_line("Initialize ThreePoint Avatar VRCPlayer[Local] 1 True 8")
        )
        client.query = (
            lambda path: {"VALUE": ["local:sdk_A"]}
            if path.endswith("change")
            else {"CONTENTS": {"Hat": {"VALUE": [False], "TYPE": "T"}}}
        )
        result = client.inspect("A", ["Hat", "Shoes"], 0)
        self.assertFalse(result["confirmed"])
        self.assertEqual(result["missing"], ["Shoes"])
        self.assertEqual(result["parameters"]["Hat"]["first"], [False])
        self.assertTrue(client.inspect("A", ["Hat"], 0)["confirmed"])
        client.check = Mock(
            side_effect=[
                client.check.return_value,
                client.check.return_value + log_line("Switching User to avatar SDK: B"),
            ]
        )
        with self.assertRaisesRegex(RuntimeError, "Session changed"):
            client.inspect("A", ["Hat"], 0)

    def test_selected_label_requires_full_name(self):
        key = wear.label("Mizuki_TestPlay_209")
        self.assertEqual(wear.selected("50K : MIzukLTestPlay—209"), key)
        self.assertNotEqual(wear.selected("SDK: Mizuki_TestPlay_208"), key)
        self.assertNotEqual(wear.selected("SDK: Mizuki_Test..."), key)


if __name__ == "__main__":
    unittest.main()
