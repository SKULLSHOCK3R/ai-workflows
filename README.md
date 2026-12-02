# CoDTriggers

DualSense adaptive triggers for eleven older Call of Duty campaigns on PC, through DSX.

CoDTriggers sets the DualSense's L2 and R2 triggers to match the weapon in your hands: a rapid buzz for automatic weapons, a trigger that breaks like a real one for semi-automatics and pistols, a heavy break for snipers, heavy resistance for launchers, and a slack R2 when the magazine is empty. It works with [DSX by Paliverse](https://store.steampowered.com/app/1812620/DSX/) and is not made or endorsed by Paliverse, Activision, Sony Interactive Entertainment or any Call of Duty studio.

**Download:** [CoDTriggers 1.0.0](https://github.com/SKULLSHOCK3R/ai-workflows/releases/tag/codtriggers-1.0.0). Download only your game's zip: each one holds the program, that game's profile, its own README and the licence.

## Games

| Game | Profile | Controller | Extra feels |
|-|-|-|-|
| World at War | `waw` | native after setting Steam launch options; a small bridge drives the menus | mounted machine guns: automatic feel; the morphine syrette: grenade feel |
| Modern Warfare Remastered | `mwr` | native (the game's Gamepad option) | Death From Above: the AC-130's 25mm, 40mm and 105mm guns get the launcher feel; underbarrel grenade launchers: grenade feel |
| Modern Warfare 2 Campaign Remastered (Battle.net) | `mw2cr` | native (the game's Gamepad option) | mounted guns and turrets: automatic feel (magazine ignored); underbarrel grenade launchers: grenade feel |
| Black Ops | `bo1` | native (the game's Gamepad option) | vehicles such as the car escape in Cuba: R2 throttle, L2 brake (a bike ride also checked); a carried and a mounted minigun, the anti-aircraft gun and the turret at the end of the Bay of Pigs mission; solo Zombies (Kino der Toten) |
| Modern Warfare 3 (2011) | `mw3` | the game has no gamepad support: CoDTriggers' controller bridge plays it | mounted turrets: automatic feel; the chopper gunner at the end of the first mission; the XM25 launcher |
| Black Ops II | `bo2` | native | mounted guns and turrets: automatic feel; the car and the F-38 jet in Cordis Die: R2 throttle, L2 brake; the Metalstorm; the Executioner: shotgun feel |
| Ghosts | `ghosts` | native | mounted turrets and the A-10 strafe run: automatic feel; the remote sniper in Struck Down; the MK32: launcher feel |
| Advanced Warfare | `aw` | native | the WASP drone's gun: automatic feel |
| Black Ops III | `bo3` | native | the turret at the end of the first mission: a gun feel |
| Infinite Warfare | `iw` | native | the energy turret in the first mission: shotgun feel; Jackal flights: the ship's guns get a gun feel; the knife: a firm, tight R2 |
| WWII | `ww2` | native (pick DSX's pad number as the controller type) | the anti-aircraft gun: automatic feel; the bipod MG42; weapons recognised by name |

Each game's own notes, with the tested game build and the exact setup steps, are in [release/notes](release/notes).

## How it works, and what it does not do

About 30 times a second CoDTriggers reads a few values from the running game's memory (the weapon in hand, its class and fire type, whether you are aiming, the magazine count) and L2 from the controller, and sends DSX the matching trigger effect over UDP to 127.0.0.1, DSX's published mod interface. It opens the game with read rights only: it never writes to the game, injects no code, changes no game file and sends nothing off your PC.

It reads only each game's single-player program. If a game's multiplayer program is running, or a community multiplayer client (Plutonium, IW4x, BOIII, T7x, H1-mod, S1x, IW6x, AlterWare and similar) is running or loaded into the game, it reads nothing at all. Black Ops III and Infinite Warfare run every mode from one program, so CoDTriggers first checks that a campaign level is loaded and otherwise reads nothing.

Modern Warfare 3's controller bridge, and World at War's menu bridge, press the game's own keys and move the mouse with Windows' SendInput, only while that game's window is in front.

It is for single-player play. Do not use trigger mods in online games. Some antivirus programs distrust any program that reads another program's memory; the full source is in this branch so you can check it and build it yourself.

## Requirements

* Windows 10 or 11, 64-bit (.NET Framework 4.8, which Windows already includes)
* One of the games above, the build named in its notes
* DSX 3 or later with incoming UDP turned on (port 6969 unless you changed it)
* A DualSense, with DSX's Controller Emulation set to Xbox 360

## Setup

1. In DSX, turn on incoming UDP.
2. In DSX, set Controller Emulation to Xbox 360.
3. Close any other program that adds a virtual controller (a game-streaming host such as Sunshine) before you start the game: several of these games read only the first controller Windows lists.
4. Do your game's own steps in its README.
5. Unzip anywhere and run CoDTriggers.exe, before or after starting the game. Leave its window open while you play.

The README.txt in each download has the full guide: checking DSX takes the commands (`--test`), tuning each feel in `CoDTriggers.json`, optional audio haptics and troubleshooting.

## Build it yourself

With Windows' own C# compiler, nothing to install:

```
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /optimize /platform:x64 /reference:System.Web.Extensions.dll /out:CoDTriggers.exe CoDTriggers.cs
CoDTriggers.exe --selftest
```

Run it beside the `profiles` folder. `release/Build-Release.ps1 -OutDir <folder>` builds, self-tests and packages one zip per game.

## Credits and licence

Created by SKULLSHOCK3R (Akshith 'Robin' Naidu): https://skullshock3r.github.io/. Uses the DSX mod interface by [Paliverse](https://github.com/Paliverse/DSX). Released under the MIT License (see [LICENSE](LICENSE)).
