# Credits and third-party notices

The [MIT license](LICENSE) covers the original code and documentation of Smarter Combat AI. Third-party material retains its own terms.

## RimWorld

[RimWorld](https://rimworldgame.com/) and its expansions are by Ludeon Studios Inc. Smarter Combat AI adapts parts of the game's visibility, cover, leaning and target checks to evaluate candidate positions. See the [RimWorld user agreement](https://rimworldgame.com/eula/).

> “Portions of the materials used to create this content/mod are trademarks and/or copyrighted works of Ludeon Studios Inc. All rights reserved by Ludeon. This content/mod is not official and is not endorsed by Ludeon.”

## Combat Extended

The [Combat Extended team and contributors](https://github.com/CombatExtended-Continued/CombatExtended/graphs/contributors) maintain Combat Extended, a continuation of the [original project](https://ludeon.com/forums/index.php?topic=33461.0).

The [compatibility assembly](https://github.com/Pernasua/SmarterCombatAI/tree/main/SmarterCombatAI.CE) adapts checks from `Verb_LaunchProjectileCE`, `Verb_ShootCE` and `GenSightCE` in [Combat Extended for RimWorld 1.7](https://github.com/CombatExtended-Continued/CombatExtended/tree/6903f44584c671de0e7c82fe2e06ea434471c9cf). The adapted checks reuse map data and buffers to evaluate multiple positions without allocating a new collection for each test.

The [upstream license notice](https://github.com/CombatExtended-Continued/CombatExtended/blob/6903f44584c671de0e7c82fe2e06ea434471c9cf/README.md#license) identifies [Creative Commons Attribution-NonCommercial-ShareAlike 4.0 International](https://creativecommons.org/licenses/by-nc-sa/4.0/). The adapted Combat Extended checks are available under those same terms.
