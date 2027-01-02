# Changelog

## 0.0.4

- ⚠️ **New bake format (v7) — start a new world and rebake.** Fixes zone-wide flat shelves on very tall terrain, where height offsets overflowed.
- Ashlands: calderas and dunes (WIP release).
- Fixed terracing on isotropic_formation slopes and on surfaces raised by other modes.
- Locations are placed on PT's real top surface, and village and dungeon pads level from Voxheim's own location modifiers.
- Per-mode `avoidlocations`: a mode fades out around locations.
- Canal and sewer networks are built once in the background and stored in the bake, instead of stalling nearby zones for over a minute on first contact.
- Live carving produces the same terrain as the bake, and repeated carves of a zone always match.
- Loading waits for real results instead of timing out into vanilla placement.
- Login and teleport hold on the loading screen until the terrain around you is baked (`loginbakehold`, now on by default), with a progress panel. A first teleport to unbaked ground can take a minute or two.
- Less hitching: cached base heights and neighbour fields, cheaper location pads, and no duplicate placement work on clients.
- `pt_bakereload` now re-skins zones by default (`pt_bakereload file` also reloads the bake).
- Removed one-off debug commands; per-zone logs are off by default (`pt_verbose on`).

## 0.0.3

- Introduced the rolling bake — the world bakes around you as you play, so pre-baking a world is rarely needed. On by default, tunable live, F8 for a status panel.
- Overhauled config handling: terrain shape (biomes.cfg), world content (placements.cfg), and local settings (client.cfg) are now separate files, and a server imposes terrain and content on its clients. Cosmetic or unused-config edits no longer invalidate a baked world.
- A server now imposes live edits to its terrain config on connected clients without a relog.
- FarLands integration: the distant far-land follows PT's terrain.
- Content and balance tweaks: disabled Fenring cave spawns; clustered swamp roots so monsters can path between them.
- Location groundwork (village & dungeon pads, entrances) now levels correctly on first visit, for all location types, and is cheaper to serve.
- Added basebuffer to pinch closed the gap at the base of the isotropic_formation mode.
- Lower serve-path hitching.

## 0.0.2

- ⚠️ **Breaking: upgrading from 0.0.1 destroys existing worlds — please start a new world. Sorry!**
- Plains cave content: ivy, shipwreck debris, seagull colonies, fuling patrols.
- Ivy lit only where daylight reaches through open air.
- Warns before loading a world with a mismatched/missing terrain version (protects vanilla saves).
- Fixed Swiss-cheese parameter blending from the strata mode.
- Draft Mistlands profile.
- New parameters for the blob modes.
- Tuned Black Forest and Mountains for traversability.
- Config comment and formatting edits no longer invalidate a baked world.

## 0.0.1

Initial release of the first four biomes.
