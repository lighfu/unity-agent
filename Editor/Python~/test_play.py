"""UnityAgent desktop SDK Test Avatar controller for a local VRChat world."""

import ctypes as ct
import http.client
import json
import re
import time
import urllib.parse
from pathlib import Path

import psutil
import win32api as api
import win32con as wc
import win32gui as gui
import win32process
import win32ui
from PIL import Image

user = ct.windll.user32
user.SetProcessDPIAware()
user.SetThreadDpiAwarenessContext(ct.c_void_p(-4))


def require(ok, reason):
    if not ok:
        raise RuntimeError(reason)


def local_session(proc):
    args = proc.cmdline()
    urls = [s for s in args if s.startswith(("--url=", "vrchat:"))]
    if (
        proc.name().lower() != "vrchat.exe"
        or "--no-vr" not in args
        or len(urls) != 1
        or not urls[0].startswith("--url=create?")
    ):
        return False
    params = urllib.parse.parse_qs(urls[0].split("?", 1)[1])
    world = params.get("url", [""])[0]
    return (
        params.get("name") == ["BuildAndRun"]
        and world.startswith("file:///")
        and world.lower().endswith(".vrcw")
        and Path(world[8:]).is_file()
    )


class Client:
    def __init__(self, port, inspect_only=False):
        matches = []
        for proc in psutil.process_iter(["name"]):
            if proc.info["name"].lower() != "vrchat.exe" or not local_session(proc):
                continue
            if any(c.laddr.port == port for c in proc.net_connections("udp")):
                matches.append(proc)
        require(
            len(matches) == 1,
            "Expected one desktop BuildAndRun local .vrcw client on this OSC port",
        )
        self.proc = matches[0]
        self.port = port
        self.hwnd = None
        if not inspect_only:
            windows = []

            def collect(hwnd, _):
                if (
                    win32process.GetWindowThreadProcessId(hwnd)[1] == self.proc.pid
                    and gui.GetClassName(hwnd) == "UnityWndClass"
                    and gui.IsWindowVisible(hwnd)
                ):
                    windows.append(hwnd)

            gui.EnumWindows(collect, None)
            require(
                len(windows) == 1, "Expected a single visible local VRChat game window"
            )
            self.hwnd = windows[0]
            _, _, w, h = gui.GetClientRect(self.hwnd)
            require(
                (w, h) == (1280, 800), "Test client requires 1280x800 desktop layout"
            )
        self.log = session_log(self.proc)
        self.check(False)
        for c in self.proc.net_connections("tcp"):
            if c.status == "LISTEN":
                self.query_port = c.laddr.port
                try:
                    info = self.query("/?HOST_INFO")
                    if (
                        info["NAME"].startswith("VRChat-Client-")
                        and info["OSC_PORT"] == port
                    ):
                        break
                except (OSError, ValueError, KeyError, http.client.HTTPException):
                    continue
        else:
            raise RuntimeError("OSCQuery did not match the local client")

    def query(self, path):
        conn = http.client.HTTPConnection("127.0.0.1", self.query_port, timeout=2)
        try:
            conn.request("GET", path)
            return json.loads(conn.getresponse().read(2097152))
        finally:
            conn.close()

    def check(self, focus=True):
        require(
            self.proc.is_running()
            and (
                self.hwnd is None
                or win32process.GetWindowThreadProcessId(self.hwnd)[1] == self.proc.pid
            )
            and local_session(self.proc),
            "Test client changed",
        )
        if self.hwnd is not None:
            require(gui.GetClientRect(self.hwnd)[2:] == (1280, 800), "Window resized")
        with self.log.open("rb") as log:
            text = log.read().decode("utf-8", errors="replace")
        require(in_local_room(text), "Not in Local Test")
        if focus:
            require(gui.GetForegroundWindow() == self.hwnd, "Focus left test client")

        return text

    def inspect(self, name, markers, seconds):
        require(
            0 <= seconds <= 10 and len(markers) <= 32,
            "Invalid sample window or parameter count",
        )
        text = self.check(False)
        report = load_report(text, name)
        target = "local:sdk_" + name
        report.update(confirmed=False, samples=0, parameters={})
        started = time.monotonic()
        while True:
            before = self.query("/avatar/change").get("VALUE")
            report["oscIdMatches"] = before == [target]
            if not report["oscIdMatches"] or not report["initialized"]:
                return report
            params = self.query("/avatar/parameters")["CONTENTS"]
            if self.query("/avatar/change").get("VALUE") != before or not params:
                raise RuntimeError(
                    "Avatar changed or OSC tree unavailable during inspection"
                )
            report["samples"] += 1
            report["parameterCount"] = len(params)
            report["missing"] = [m for m in markers if m not in params]
            for key in markers:
                if key not in params:
                    continue
                node = params[key]
                value = node.get("VALUE")
                item = report["parameters"].setdefault(
                    key,
                    {
                        "type": node.get("TYPE"),
                        "first": value,
                        "last": value,
                        "changes": 0,
                        "transitions": [],
                    },
                )
                if item["last"] != value:
                    item["last"] = value
                    item["changes"] += 1
                    if item["changes"] <= 16:
                        item["transitions"].append(
                            {
                                "ms": round((time.monotonic() - started) * 1000),
                                "value": value,
                            }
                        )
            elapsed = time.monotonic() - started
            if elapsed >= seconds or report["missing"]:
                break
            time.sleep(min(0.2, seconds - elapsed))
        current = self.check(False)
        require(
            current.startswith(text)
            and not re.search(
                r"\[Behaviour\] (Switching |Entering Room:|Initialize \w+ Avatar VRCPlayer\[Local\])",
                current[len(text) :],
            ),
            "Session changed during inspection; retry after initialization",
        )
        report["confirmed"] = not report["missing"]
        return report

    def capture_avatar(self, name, markers, view):
        require(view in ("body", "face", "both"), "Expected body, face or both")
        require(self.confirmed(name, markers), "Expected avatar not confirmed")
        frame = tracking_view(self.capture(), view)
        require(self.confirmed(name, markers), "Avatar changed during capture")
        return self.save_image(frame, name, view)

    def start_observer(self, profile, port):
        import subprocess

        viewer, target = self.camera_ids()
        require(viewer == target, "Select the subject client")
        require(
            0 <= profile <= 999 and 1024 <= port <= 65534, "Invalid profile or port"
        )
        for proc in psutil.process_iter(["name"]):
            if proc.info["name"].lower() == "vrchat.exe":
                args = proc.cmdline()
                active = next(
                    (a.split("=", 1)[1] for a in args if a.startswith("--profile=")),
                    "0",
                )
                require(active != str(profile), "Observer profile already in use")
        require(
            not any(
                c.laddr.port in (port, port + 1) for c in psutil.net_connections("udp")
            ),
            "Observer port pair in use",
        )
        url = next(a for a in self.proc.cmdline() if a.startswith("--url="))
        params = urllib.parse.parse_qs(url.split("?", 1)[1])
        require(
            params.get("hidden") == ["true"]
            and len(params.get("roomId", [])) == 1
            and params["roomId"][0].isdigit(),
            "Expected a hidden SDK test room",
        )
        exe = Path(self.proc.exe())
        self.check(False)
        process = subprocess.Popen(
            [
                str(exe),
                url,
                f"--profile={profile}",
                "--no-vr",
                "--enable-sdk-log-levels",
                "--enable-udon-debug-logging",
                "--enable-debug-gui",
                f"--osc={port}:127.0.0.1:{port + 1}",
                "-screen-width",
                "1280",
                "-screen-height",
                "800",
                "-screen-fullscreen",
                "0",
            ],
            cwd=exe.parent,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        started = psutil.Process(process.pid)
        for _ in range(80):
            time.sleep(0.5)
            require(process.poll() is None, "Observer exited before joining")
            try:
                log = session_log(started)
            except RuntimeError:
                continue
            events = log.read_bytes()
            if b"OnJoinRoomFailed" in events:
                raise RuntimeError(
                    f"VRChat rejected observer join (PID {process.pid}); check {log.name}"
                )
            if b"[UnityAgentCamera] viewer=" in events:
                observer = Client(port, inspect_only=True)
                ids = observer.camera_ids()
                self.check(False)
                require(
                    observer.proc.pid == process.pid
                    and ids[0] != target
                    and ids[1] == target
                    and self.camera_ids() == (viewer, target),
                    "Observer did not acquire the subject",
                )
                return dict(
                    pid=process.pid, port=port, viewerId=ids[0], targetId=target
                )
        raise RuntimeError(
            f"Observer not confirmed within 40 seconds (PID {process.pid})"
        )

    def capture_remote(self, view):
        require(view in ("body", "face", "both"), "Expected body, face or both")
        before = self.camera_ids()
        require(before[0] != before[1], "Camera is tracking the local player")
        frame = tracking_view(self.capture(), view, remote=True)
        self.check(False)
        require(before == self.camera_ids(), "Observation target changed")
        result = self.save_image(frame, None, view)
        result.update(viewerId=before[0], targetId=before[1], source="remote")
        return result

    def camera_ids(self):
        events = re.findall(
            rb"\[UnityAgentCamera\] viewer=(\d+) target=(\d+)", self.log.read_bytes()
        )
        require(events, "No tracking target in this client log")
        return tuple(map(int, events[-1]))

    @staticmethod
    def save_image(frame, name, view):
        from tempfile import NamedTemporaryFile

        folder = Path.cwd() / "Library" / "UnityAgent" / "TestPlay"
        folder.mkdir(exist_ok=True, parents=True)
        with NamedTemporaryFile(
            dir=folder, prefix=view + "-", suffix=".png", delete=False
        ) as out:
            frame.save(out, format="PNG")
        return {
            "avatar": name,
            "view": view,
            "image": out.name,
            "width": frame.width,
            "height": frame.height,
        }

    def capture(self):
        self.check(False)
        h = self.hwnd
        _, _, w, height = gui.GetClientRect(h)
        require(
            w >= 800 and height >= 500 and not gui.IsIconic(h),
            "Test client minimized or too small",
        )
        dc = gui.GetDC(h)
        src = win32ui.CreateDCFromHandle(dc)
        dest = src.CreateCompatibleDC()
        bm = win32ui.CreateBitmap()
        bm.CreateCompatibleBitmap(src, w, height)
        dest.SelectObject(bm)
        try:
            require(
                user.PrintWindow(h, dest.GetSafeHdc(), 3),
                "Cannot capture local test client",
            )
            return Image.frombytes(
                "RGB", (w, height), bm.GetBitmapBits(True), "raw", "BGRX", 0, 1
            )
        finally:
            dest.DeleteDC()
            src.DeleteDC()
            gui.ReleaseDC(h, dc)
            gui.DeleteObject(bm.GetHandle())

    def activate(self):
        self.check(False)
        if gui.GetForegroundWindow() != self.hwnd:
            try:
                gui.SetForegroundWindow(self.hwnd)
            except gui.error:
                pass
            time.sleep(0.45)
            if gui.GetForegroundWindow() != self.hwnd:
                # Windows may refuse foreground activation for a background client.
                self.check(False)
                gui.ShowWindow(self.hwnd, wc.SW_MINIMIZE)
                time.sleep(0.3)
                gui.ShowWindow(self.hwnd, wc.SW_RESTORE)
                time.sleep(0.6)
        self.check()

    def quick_menu(self):
        import socket
        import struct

        self.check()
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
            for value in (1, 0):
                data = (
                    b"/input/QuickMenuToggleLeft".ljust(28, b"\0")
                    + b",i\0\0"
                    + struct.pack(">i", value)
                )
                sock.sendto(data, ("127.0.0.1", self.port))
                time.sleep(0.18)
        time.sleep(0.9)

    # Calibration is relative to a 960x600 reference layout. All input is
    # gated by the process, room, window, foreground and cursor checks.
    def point(self, x, y):
        self.check()
        _, _, w, h = gui.GetClientRect(self.hwnd)
        pos = gui.ClientToScreen(self.hwnd, (round(x * w / 960), round(y * h / 600)))
        require(gui.WindowFromPoint(pos) == self.hwnd, "Target obscured")
        api.SetCursorPos(pos)
        time.sleep(0.27)
        self.check()
        require(
            gui.GetCursorPos() == pos and gui.WindowFromPoint(pos) == self.hwnd,
            "Pointer moved",
        )
        return pos

    def click(self, x, y):
        self.point(x, y)
        api.mouse_event(wc.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, 0)
        try:
            time.sleep(0.12)
        finally:
            api.mouse_event(wc.MOUSEEVENTF_LEFTUP, 0, 0, 0, 0)
        time.sleep(1.1)

    def scroll(self, x, y, steps):
        self.point(x, y)
        self.check()
        api.mouse_event(wc.MOUSEEVENTF_WHEEL, 0, 0, steps * 120, 0)
        time.sleep(1)

    def read(self, rect, zoom=4):
        import asyncio
        from winrt.windows.graphics.imaging import SoftwareBitmap, BitmapPixelFormat
        from winrt.windows.media.ocr import OcrEngine
        from winrt.windows.storage.streams import DataWriter

        image = self.capture()
        x, y, r, b = rect
        crop = image.crop(tuple(round(a * image.width / 960) for a in rect))
        crop = crop.resize(((r - x) * zoom, (b - y) * zoom), Image.Resampling.LANCZOS)
        crop = (
            crop.getchannel("R").point(lambda v: 255 if v < 86 else 0).convert("RGBA")
        )
        writer = DataWriter()
        writer.write_bytes(crop.tobytes())
        bitmap = SoftwareBitmap.create_copy_from_buffer(
            writer.detach_buffer(), BitmapPixelFormat.BGRA8, *crop.size
        )

        async def recognize():
            return await OcrEngine.try_create_from_user_profile_languages().recognize_async(
                bitmap
            )

        return asyncio.run(recognize()).text

    def on_sdk(self):
        title = compact(self.read((318, 85, 510, 119)))
        return "テストアバ" in title or "testavatar" in title

    def menu(self):
        title = compact(self.read((166, 84, 296, 117)))
        return "アバター" in title or "avatars" in title

    def quick(self):
        return compact(self.read((530, 362, 621, 386))) in ("アバター", "avatars")

    def sdk_list(self):
        if not self.menu():
            if not self.quick():
                self.quick_menu()
            require(self.quick(), "Expected the Launch Pad avatar button")
            self.click(574, 357)
        require(self.menu(), "Expected avatar menu")
        if not self.on_sdk():
            self.scroll(248, 358, -12)
            require(self.menu(), "Avatar menu changed")
            category = compact(self.read((170, 432, 296, 472)))
            require(
                "テストアバ" in category or "testava" in category,
                "SDK category not visible",
            )
            self.click(232, 454)
        require(self.on_sdk(), "Expected SDK Test Avatars")

        def compact_view():
            return (
                len(
                    re.findall(
                        r"[s5][d0]k[:：]", compact(self.read((300, 128, 646, 165)))
                    )
                )
                >= 1
            )

        if not compact_view():
            self.click(527, 100)
        require(self.on_sdk() and compact_view(), "Expected compact SDK avatar list")

    def select(self, name):
        files = sorted(
            avatar_dir().glob("*.vrca"),
            key=lambda f: re.sub(r"[^a-z0-9]", "", f.stem.lower()) or f.stem,
        )
        index = [p.stem for p in files].index(name)
        require(index < 27, "Only first visible page supported")
        # File order is only a hint. The selected preview MUST match before Apply.
        col, row = index % 3, index // 3
        self.click(355 + 115 * col, 146 + 37 * row)
        self.point(641, 350)
        time.sleep(1.0)

    def apply_selected(self, name, markers):
        require(self.on_sdk(), "Not on SDK Test Avatars")
        key = label(name)
        require(
            len(key) >= 4
            and sum(label(p.stem) == key for p in avatar_dir().glob("*.vrca")) == 1,
            "Ambiguous local avatar name",
        )
        require(
            any(
                selected(self.read((659, 394, 794, 414), z)) == key
                for z in (8, 7, 9, 4)
            ),
            "Selected avatar name not confirmed",
        )
        require(
            compact(self.read((660, 414, 795, 440))) in ("適用", "apply"),
            "Apply button not confirmed",
        )
        start = self.log.stat().st_size
        self.click(726, 425)
        for _ in range(68):
            if self.confirmed(name, markers, start):
                return "Applied SDK test avatar: " + name
            time.sleep(0.5)
        raise RuntimeError(
            "Apply sent but client load not confirmed. Check the client log."
        )

    def confirmed(self, name, markers, offset=0):
        self.check(False)
        with self.log.open("rb") as log:
            log.seek(offset)
            loaded = last_load(log.read().decode("utf-8", errors="replace"))
        target = "local:sdk_" + name
        if loaded != target:
            return False
        try:
            return self.query("/avatar/change").get("VALUE") == [
                target
            ] and self.matches(markers)
        except (json.JSONDecodeError, KeyError, http.client.HTTPException, OSError):
            # The OSC tree disappears briefly between the loading and final avatars.
            return False

    def run(self, name, markers):
        require(
            Path(name).name == name
            and name
            and ":" not in name
            and (avatar_dir() / (name + ".vrca")).is_file(),
            "Unknown SDK test avatar",
        )
        if self.confirmed(name, markers):
            return "Already wearing SDK test avatar: " + name
        self.activate()
        self.sdk_list()
        self.select(name)
        result = self.apply_selected(name, markers)
        if self.on_sdk() and gui.GetForegroundWindow() == self.hwnd:
            self.quick_menu()
        return result

    def matches(self, markers):
        params = self.query("/avatar/parameters")["CONTENTS"]
        return bool(params) and set(markers).issubset(params)


def tracking_view(image, view, remote=False):
    # These are the two camera render targets, not crops of a stationary mirror.
    w, h = image.size
    cyan = image.getpixel((int(0.005 * w), h - 5))
    role = image.getpixel((int(0.015 * w), h - 5))
    require(
        cyan[0] < 55
        and min(cyan[1:]) > 200
        and role[0] > 200
        and (
            role[1] > 200 and role[2] < 55 if remote else role[1] < 55 and role[2] > 200
        ),
        "Tracking cameras not detected. Use the TrackedAvatarCamera world with menus closed.",
    )
    panels = {
        "body": image.crop((0, 0, w // 2, h - 12)),
        "face": image.crop((w // 2, 0, w, h - 12)),
    }
    for name, panel in panels.items():
        if view in ("both", name):
            require(
                any(hi - lo > 12 for lo, hi in panel.getextrema()),
                f"Camera feed appears blank ({name})",
            )
    return image.crop((0, 0, w, h - 12)) if view == "both" else panels[view]


def avatar_dir():
    return Path.home() / "AppData/LocalLow/VRChat/VRChat/Avatars"


def compact(s):
    return "".join(s.lower().split())


def label(s):
    return re.sub(r"[_ー—–-]", "", compact(s)).replace("l", "i")


def selected(s):
    return label(re.sub(r"^(sdk|s0k|50k|5dk)[:：]", "", compact(s)))


def in_local_room(text):
    rooms = re.findall(
        r"(?m)^\d{4}\.\d\d\.\d\d [^\n]*? -  \[Behaviour\] (Entering Room: [^\r\n]*|OnLeftRoom|Left room|OnJoinRoomFailed|Beginning room transition)",
        text,
    )
    return bool(rooms and rooms[-1].strip() == "Entering Room: Local Test")


SWITCH = re.compile(
    r"(?m)^\d{4}\.\d\d\.\d\d [^\n]*? -  \[Behaviour\] Switching [^\n]*? to avatar ([^\r\n]+)"
)


def latest_switch(text):
    # A different room or a newer switch invalidates all previous evidence.
    session = text.rsplit("[Behaviour] Entering Room:", 1)[-1]
    last = None
    for match in SWITCH.finditer(session):
        last = match
    if not last:
        return None, ""
    return last[1].strip(), session[last.end() :]


def initialized(events):
    return bool(
        re.search(r"\[Behaviour\] Initialize \w+ Avatar VRCPlayer\[Local\]", events)
    )


def last_load(text):
    # Re-applying a cached avatar can omit "Loading Avatar Data".
    name, events = latest_switch(text)
    if not name or not name.startswith("SDK: ") or not initialized(events):
        return None
    return "local:sdk_" + name[5:]


def load_report(text, name):
    current, events = latest_switch(text)
    matches = current == "SDK: " + name
    report = {
        "avatar": name,
        "switchMatches": matches,
        "initialized": matches and initialized(events),
    }
    if matches:
        # Only return known diagnostic fields. Logs can contain unrelated account data.
        duplicates = re.findall(
            r"\[Behaviour\] Avatar Expression Parameter '([^\r\n]+?)' duplicate definition,[^\r\n]*?original type '(\w+)'",
            events,
        )
        report["duplicateParameters"] = [
            {"name": key, "keptType": kind} for key, kind in dict.fromkeys(duplicates)
        ][:32]
        colliders = re.findall(r"\[Behaviour\] Avatar has (\d+) colliders\.", events)
        report["colliderWarningCount"] = int(colliders[-1]) if colliders else None
    return report


def session_log(proc):
    args = [x for x in proc.cmdline() if x.startswith(("--url=", "--osc="))]
    for log in sorted(avatar_dir().parent.glob("output_log_*.txt"), reverse=True):
        if log.stat().st_mtime < proc.create_time() - 10:
            continue
        with log.open("rb") as stream:
            head = stream.read(65536).decode("utf-8", errors="replace")
        if (
            all(("Arg: " + arg) in head for arg in args)
            and abs(log.stat().st_ctime - proc.create_time()) < 60
        ):
            return log
    raise RuntimeError("No matching BuildAndRun log for this process")


if __name__ == "__main__":
    import sys

    sys.stdout.reconfigure(encoding="utf-8")
    try:
        request = json.load(sys.stdin.buffer)
        op = request.get("operation", "wear")
        require(
            op in ("wear", "inspect", "capture", "observe", "join"),
            "Unknown Test Play operation",
        )
        client = Client(request["port"], inspect_only=op in ("inspect", "join"))
        if op == "join":
            print(
                json.dumps(
                    client.start_observer(request["profile"], request["observerPort"])
                )
            )
        elif op == "observe":
            print(json.dumps(client.capture_remote(request["view"])))
        elif op == "capture":
            print(
                json.dumps(
                    client.capture_avatar(
                        request["name"], request["markers"], request["view"]
                    ),
                    ensure_ascii=False,
                )
            )
        elif op == "inspect":
            report = client.inspect(
                request["name"], request["markers"], request["seconds"]
            )
            print(json.dumps(report, ensure_ascii=False, allow_nan=False))
        else:
            print(client.run(request["name"], request["markers"]))
    except Exception as error:
        print("Error:", error)
        sys.exit(1)
