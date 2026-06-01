#!/usr/bin/env python3
"""Restart Rhino + Grasshopper with template, then wait for AgentGrasshopper ready."""
import subprocess
import socket
import time
import sys

def log(msg):
    print(f"[{time.strftime('%H:%M:%S')}] {msg}", flush=True)

def wait_tcp(port=18792, retries=60, delay=2):
    for i in range(retries):
        try:
            s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            s.settimeout(2)
            s.connect(("127.0.0.1", port))
            s.close()
            return True
        except (ConnectionRefusedError, OSError):
            if i < retries - 1:
                time.sleep(delay)
    return False

def main():
    log("Killing existing Rhino...")
    subprocess.run(["pkill", "-9", "-f", "Rhinoceros"], capture_output=True)
    time.sleep(2)

    log("Launching Rhino 8...")
    subprocess.Popen(["open", "/Applications/Rhino 8.app"])

    log("Waiting 8 seconds for Rhino UI to load...")
    time.sleep(8)

    log("Running 'New' command via AppleScript...")
    subprocess.run([
        "osascript", "-e",
        'tell application "Rhino 8" to activate',
        "-e", 'delay 0.5',
        "-e", 'tell application "System Events"',
        # Run "New" to open template dialog
        "-e", '  keystroke "n" using {command down}',
        "-e", '  delay 1.5',
        # Select 小模型-米 (Small Model - Meters) using clipboard paste
        "-e", '  set the clipboard to "小模型-米"',
        "-e", '  delay 0.2',
        "-e", '  keystroke "v" using command down',
        "-e", '  delay 0.5',
        "-e", '  key code 36',  # Enter to confirm
        "-e", '  delay 2',
        "-e", 'end tell'
    ], capture_output=True, timeout=30)
    log("New model created (小模型-米)")

    log("Opening Grasshopper via clipboard paste...")
    subprocess.run([
        "osascript", "-e",
        'tell application "Rhino 8" to activate',
        "-e", 'delay 0.3',
        "-e", 'tell application "System Events"',
        "-e", '  key code 53',  # Escape: clear command line
        "-e", '  delay 0.2',
        "-e", '  set the clipboard to "_grasshopper"',
        "-e", '  delay 0.1',
        "-e", '  keystroke "v" using command down',
        "-e", '  delay 0.3',
        "-e", '  key code 36',  # Enter
        "-e", '  delay 3',
        "-e", '  key code 53',  # Escape: dismiss Start page
        "-e", '  delay 0.3',
        "-e", '  key code 53',
        "-e", 'end tell'
    ], capture_output=True, timeout=20)

    log("Waiting for AgentGrasshopper TCP ready...")
    if wait_tcp():
        log("AgentGrasshopper is ready!")
        return 0
    else:
        log("ERROR: AgentGrasshopper not reachable after timeout")
        return 1

if __name__ == "__main__":
    sys.exit(main())
