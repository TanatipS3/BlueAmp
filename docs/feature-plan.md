# BlueAmp — Feature Plan (next release)

This plan picks the features that would be a waste to leave out: each one is cheap
to build on what already exists, costs nothing while idle, and makes the app more
useful or more honest. It sits between the shipped v1 and the larger v2 roadmap
items (speakerphone, automations) in [roadmap.md](roadmap.md).

## The test every feature had to pass

1. **Event-driven.** No polling loop, no background thread, no timer while the popup is hidden.
2. **No new dependency.** Windows APIs and what is already in the project only.
3. **Transparent.** It either shows the user something true about the connection or removes a step.
4. **Buildable and checkable now.** No feature whose core depends on hardware behaviour that has not been tried.

## Building now

| # | Feature | Why it earns its place | How it works | Idle cost |
|---|---|---|---|---|
| 1 | **Notifications** | Today a drop is invisible unless the popup is open. The app's whole point is telling you what happened. | Tray balloon on connect, drop, reconnect failure and connect failure, only while the popup is closed. Setting: *Show notifications* (on). | None |
| 2 | **Global shortcut** | Connecting should not need the mouse. | `Ctrl+Alt+B` toggles the connection to the last phone, via `RegisterHotKey` on the existing hidden window. If the shortcut is taken, a warning is logged and nothing else changes. Setting: *Global shortcut* (on). | None |
| 3 | **Quick connect from the tray menu** | Right-click already exists; the phones should be in it. | Paired phones listed in the right-click menu, built only when the menu opens. Middle-click on the icon toggles the connection. | None |
| 4 | **Second launch opens the popup** | Launching the app again currently does nothing visible, which looks broken. | The second process signals the first and exits; the first opens its popup. | None |
| 5 | **Session facts** | "Connected" says nothing about stability. | Popup shows how long the phone has been connected and how many automatic reconnects happened. Computed when painted, no timer. | None |
| 6 | **Diagnostics report** | Copying the log loses the context needed to debug it. | *Save report…* writes app version, Windows version, settings, connection state, the log and the tail of `crash.log` to one text file. Bluetooth addresses are left out. | None |
| 7 | **Readable diagnostics** | The detail line (the real error code) is cut off with an ellipsis. | Rows expand to show the full message and detail; tags shown as chips; filtered count. | None |
| 8 | **Keyboard and hover in the popup** | A custom-drawn UI still has to behave like a real one. | Esc closes, arrows move between phones, Enter acts; hover and pressed states everywhere. | None |

## Next, after trying on real hardware

These are promising but depend on behaviour that has to be observed with a phone
connected before any UI is designed around it.

| Feature | What has to be checked first |
|---|---|
| **Phone volume slider** | Whether the phone's incoming-stream endpoint ("… A2DP SNK") accepts volume changes that affect only the phone's audio. If it does, this is the per-device volume from the v3 roadmap, almost for free. |
| **Now playing + play/pause/skip** | Whether Windows exposes the phone's AVRCP session through the system media transport controls when the PC is the A2DP sink. If it does not, this needs a different approach and should stay out. |
| **On-connect actions** (set PC volume, pause PC media) | Straightforward to build; held back only so the automation model in the v2 roadmap is designed once, not twice. |
| **Auto-connect when the phone comes back in range** | Needs a presence signal that does not poll. The paired-device watcher does not provide one. |

## Deliberately not doing

- **Light theme.** Doubles the visual surface to maintain for a popup that is open for seconds.
- **In-app updater.** Network code and background checks contradict "does nothing while idle"; GitHub Releases is enough.
- **Anything in the roadmap's "never" list** (EQ, transcription, codecs beyond SBC).
