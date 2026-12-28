"""Opens Stem Player in its own window."""
import ctypes
import os
import sys
import urllib.request
from pathlib import Path

HERE = Path(__file__).resolve().parent
DATA = Path(os.environ["LOCALAPPDATA"]) / "Stem Player"  # window settings and log
sys.path.insert(0, str(HERE))
import server  # noqa: E402


def fail(message):
    ctypes.windll.user32.MessageBoxW(None, message, "Stem Player", 0x10)
    sys.exit(1)


def already_open():
    request = urllib.request.Request(server.URL + "api/show", data=b"", method="POST")
    try:
        with urllib.request.urlopen(request, timeout=3) as reply:
            return b"Stem Player" in reply.read()
    except OSError:
        return False


def main():
    DATA.mkdir(parents=True, exist_ok=True)
    try:
        server.start()
    except OSError:
        if already_open():
            return
        fail(f"Another program is using port {server.PORT}, which Stem Player needs. "
             "Close that program and try again.")
    # There is no console, so messages go to a log file.
    sys.stdout = sys.stderr = open(DATA / "log.txt", "w", encoding="utf-8", buffering=1)

    import webview

    ctypes.windll.shell32.SetCurrentProcessExplicitAppUserModelID("StemPlayer")
    window = webview.create_window(
        "Stem Player", server.URL, width=1180, height=860, min_size=(480, 480),
        background_color="#17211f")

    def set_icon():
        from System.Drawing import Icon
        window.native.Icon = Icon(str(HERE / "icon.ico"))

    def show():
        window.restore()
        window.on_top = True   # brings it in front of other windows
        window.on_top = False

    window.events.before_show += set_icon
    server.show_window = show
    webview.start(private_mode=False, storage_path=str(DATA / "window"))
    os._exit(0)  # also ends a split that is still running


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        fail(f"Stem Player couldn't start.\n\n{error}")
