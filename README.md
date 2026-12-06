# DesCast

Flat screens you can place anywhere inside a house. They sit in world space and get hidden properly
by walls, furniture and people.

## Install

Add this to Dalamud, Settings, Experimental, Custom Plugin Repositories:

```
https://raw.githubusercontent.com/deserokk/DalamudPlugins/main/pluginmaster.json
```

Then install DesCast. `/descast` opens it.

## Prior art for synchronized playback

DesCast shares a **manifest**: a description of what a screen is and what it should show. The
content itself is never moved between players — each client resolves and fetches it. That is the
part this plugin already settles, and it is what makes audio and video an extension rather than a
redesign.

What it does **not** settle is playback: a shared position, play/pause/seek, and what a late
joiner sees.

A reference implementation of exactly that, on the same architecture, is
[Viewpoint - 3D Working TVs & Radios](https://steamcommunity.com/sharedfiles/filedetails/?id=3821610732)
for Project Zomboid. Same core choice — each client streams independently, only a timestamp and a
transport state are shared — and it has worked answers to the three questions above, plus two
details worth stealing:

- **Resume where you stopped.** Its VHS tapes remember a position across sessions. Nobody watches
  a forty-minute video in one sitting.
- **Scoped audio.** Its sync has a boundary (a room); here the boundary would be a follow list or
  a party rather than a distance, but the principle is that a shared position needs an edge.

Noted because the convergence was independent: DesCast reached the manifest-not-payload design in
September 2026 without reference to it.

## Licence

AGPL-3.0. See [LICENSE](LICENSE).
