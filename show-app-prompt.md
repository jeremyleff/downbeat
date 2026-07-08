# Build Prompt: Lightweight Live Presentation App

Build a local, browser-based live presentation app for running a show from a single laptop with **no internet dependency**. Content is only ever **video, image, or self-contained animated HTML**. The operator cues slides by hand, song by song. This will run live in front of an audience, so **reliability and instant operator control matter more than features**.

## Core principles (do not violate)
- **Runs fully offline on one machine.** No cloud calls, no CDN, all paths relative/local.
- **Never white-screen the audience.** Any error, missing file, or broken slide must degrade gracefully (hold the last good frame or go black), never crash the output.
- **Hot reload must never lose the live position.** Editing content mid-show updates the slides but keeps the operator on the current slide and keeps it playing. More on this below.
- **Two separate windows**, synced, so the operator screen is never visible to the audience.

## Stack
- **Vite** dev server (provides hot module reload and serves over localhost only).
- **Vanilla JS/TS + HTML + CSS.** Keep dependencies minimal; fewer moving parts = more reliable. No heavy framework unless it earns its place.
- Two entry points: `index.html` (operator) and `output.html` (audience output).

## Architecture: two windows + BroadcastChannel
- **Output window** (`output.html`): true fullscreen, black background, no cursor, no scrollbars. Renders the current slide and nothing else. Handles transitions, the blackout overlay, and audio playback. It is a *pure follower* of show state.
- **Operator window** (`index.html`): a grid of slide **thumbnails** with the current and next slides clearly marked, plus transport controls (prev / next / go-to), a big **BLACKOUT** button, and an audio panel. It also has an "Open Output Window" button.
- Sync the two windows with the **BroadcastChannel API** (channel name `show`). Operator is the single source of truth; it broadcasts state, output reflects it. This is same-origin, in-browser messaging, so **no server or network is involved** in the sync.
- Persist the live show state (current index, blackout on/off) to `localStorage` and re-broadcast on load, so an accidental refresh or a hot reload **recovers to the exact current slide**, never jumps to slide 1.

## Content manifest (`show.json`)
The whole show is driven by one editable JSON file:
```json
{
  "title": "AKO Reunion - 2000s Band",
  "settings": {
    "transition": "fade",
    "transitionMs": 400
  },
  "slides": [
    { "id": "01", "type": "video", "src": "media/01-st-thomas.mp4", "label": "St. Thomas", "video": { "mode": "loop" } },
    { "id": "02", "type": "image", "src": "media/02-feeling-good.png", "label": "Feeling Good" },
    { "id": "03", "type": "html",  "src": "slides/woodchoppers/index.html", "label": "Woodchopper's Ball" }
  ]
}
```
- `type` is one of `video`, `image`, `html`.
- `video.mode` is `loop` (loop while the slide is up) or `once-hold` (play once, hold last frame).
- HTML slides are self-contained folders served locally; render them in an **iframe** so they run in real Chrome at full fidelity.

## Slide rendering rules
- **image**: contain/fill an `<img>` centered on black.
- **video**: `<video>` that **restarts from 0 each time the slide is entered**; honor `loop` vs `once-hold`. Mute unless a slide explicitly opts into its own audio.
- **html**: load the slide's `index.html` in an iframe. **Re-trigger the animation on slide enter** (reload the iframe, or postMessage a `play` event if the slide listens for one). Animations should be designed to read as fully composed from frame one, but the app must still replay them cleanly on cue.
- **Preload the next slide's media** while the current one is showing, so advancing has no hitch.

## Thumbnails (operator only)
- image → the image.
- video → a poster frame (seek a `<video>` to ~1s and draw to canvas, or use an optional `poster` field if present).
- html → a live, scaled-down iframe preview (or a cached snapshot). Must be recognizable, not blank.

## Transitions
- Crossfade between slides via two stacked layers (fade old out, new in) using `settings.transitionMs`. Also support an instant `cut`. Configurable per-show in settings; optionally per-slide.

## Blackout (panic button)
- A full-screen black overlay on the output, top-most z-index, toggled **instantly**.
- Operator: a large BLACKOUT button.
- Keyboard: a dedicated key (e.g. `B`) works from the operator window and toggles output blackout via BroadcastChannel. Must be instant and reliable. This is the single most important control in the app.

## Keyboard shortcuts (operator window)
- `→` / `Space` = next, `←` = previous.
- `B` = toggle blackout.
- Number keys / click a thumbnail = jump directly to that slide.

## Audio module (secondary — build after the slide engine is rock solid)
Use the **Web Audio API**:
- A looping/shuffling **background music bed** from a list of local tracks in `show.json` settings, routed through a gain node.
- **Ducking**: triggering a pre-recorded announcement clip ramps the bed gain down, plays the announcement, then ramps it back up.
- Operator controls: play/pause bed, bed volume, and a button per announcement.
Keep this modular so a failure here can never take down the slide engine.

## Hot reload behavior (critical)
- Vite HMR handles code edits automatically.
- **Watch `show.json`**: on change, reload the manifest and refresh the operator thumbnails and the output's current slide **without changing the current index and without restarting a video/animation that didn't change**. If the currently-showing slide's own definition changed, re-render just that slide.
- **Watch HTML slide files**: editing a slide's files reloads that slide's iframe; if it's the live slide, replay it in place.
- **Suppress the Vite error overlay on the output window** so a transient dev error is never shown to the audience; log errors to the operator window instead.

## Reliability guardrails (implement explicitly)
- Missing/broken media → render a labeled placeholder card on operator and black (or last good frame) on output; log it; never throw to a white screen.
- Wrap slide rendering in error handling; the output window must survive a bad slide.
- Output window: hide cursor after idle, disable text selection, prevent accidental scroll/zoom, lock to fullscreen.
- All state recoverable from `localStorage` so a refresh during the show resumes exactly where it was.

## File structure
```
show-app/
  show.json
  media/            # mp4, png, jpg
  slides/           # one folder per animated HTML slide (each with index.html)
  src/              # app code (operator + output + shared state/bus)
  index.html        # operator window
  output.html       # audience output window
  vite.config.js
  README.md
```

## Build order (do this in sequence)
1. Project scaffold + `show.json` loader + the two windows wired over BroadcastChannel with persisted state.
2. Slide engine: image, video, html rendering with correct enter/replay behavior and next-media preload.
3. Operator UI: thumbnails, current/next markers, transport, keyboard shortcuts.
4. **Blackout** + transitions.
5. Hot reload for `show.json` and slide files, preserving live position.
6. Reliability guardrails and graceful-failure handling.
7. Audio module (bed + ducking) last.

## Deliverable
A working app plus a short `README.md` covering: `npm install`, `npm run dev`, opening the operator at localhost, clicking "Open Output Window," dragging it to the projector, and going fullscreen. Include a small sample `show.json` with one image, one video, and one HTML slide so it runs immediately on first launch.
