CoDTriggers {VERSION} for {GAME_NAME}
DualSense adaptive triggers for single-player {GAME_NAME} on PC
(the modes covered are under THIS GAME).
Works with DSX ("DSX by Paliverse"); not made or endorsed by Paliverse, Activision, Sony Interactive Entertainment or any
Call of Duty studio. Free and open source (MIT License).

WHAT IT DOES
While the game runs, CoDTriggers sets the DualSense's adaptive triggers to match the weapon in your hands:

  Weapon or moment            R2 (fire)                              L2 (aim)
  Automatic weapons           rapid buzz as you fire                 firm resistance
  Burst weapons               a slower buzz                          firm resistance
  Semi-automatic and pistols  a trigger that breaks like a real one  firm resistance
  Shotguns                    a heavier break                        firm resistance
  Snipers                     a heavy, stiff break                   heavy resistance
  Launchers                   heavy resistance                       heavy resistance
  Tank and other cannons      one heavy break per shell              set per game
  Grenades in hand            moderate resistance                    off
  Magazine empty              slack (time to reload)                 firm resistance
  Knife                       off                                    off
  Menus, loading, cutscenes   your own DSX profile, or as THIS GAME says

Each feel applies only where the game tells that kind of weapon apart: some games file snipers with rifles or
grenades with launchers, and some keep the weapon's feel in the pause menu. THIS GAME says how this game does it.
With no weapon in hand the triggers are off or back on your DSX profile, depending on the game.
While you aim down the sights, L2 keeps a lighter hold so it does not tire your finger. When the game closes, or
you close CoDTriggers, DSX gives the controller back to your own DSX profile.

With DSX 3 Beta 3 or later, CoDTriggers also asks DSX to drive the controller's haptics from the game's own sound,
at your own DSX haptics strength. Older DSX builds do not offer this; CoDTriggers says so once and the triggers
work as before. To leave haptics to your DSX profile, set "audio_haptics": false in CoDTriggers.json (see TUNING).

THIS GAME
{GAME_NOTES}

HOW IT WORKS, AND WHAT IT DOES NOT DO
About 30 times a second CoDTriggers reads a few values from the game's memory (which weapon is in hand, its class and
fire type, whether you are aiming, the magazine count and, in some games, the vehicle or mounted gun you are using)
and the L2 trigger, and in some games the buttons, from the controller, and sends DSX the matching trigger effect over
UDP to 127.0.0.1 (DSX's published mod interface). It opens the game with read rights only. It never writes to the
game, injects nothing, changes no game file and sends nothing off your PC.
  Programs it reads: {READS}
  Programs it never touches: {NEVER}
If any of those never-touch programs is running, or a community multiplayer client (Plutonium, IW4x, BOIII,
T7x, H1-mod, S1x, IW6x, AlterWare and similar) is running or loaded into the game, CoDTriggers reads nothing at
all. It is for single-player play only.
The only files it reads are the profile in its profiles folder, CoDTriggers.json in its own folder if you
create one, and the port number DSX writes to %LOCALAPPDATA%\DSX\DSX_UDP_PortNumber.txt.
The full source code is CoDTriggers.cs in this folder; you can build the exe yourself with the command at the top
of that file (Windows' own C# compiler). Some antivirus programs distrust any program that reads another
program's memory; the source is here so you can check it.

REQUIREMENTS
- Windows 10 or 11, 64-bit (uses .NET Framework 4.8, which Windows already includes)
- {GAME_NAME}, the build named under THIS GAME.
  A game update can move the values CoDTriggers reads; it then
  leaves the triggers on your DSX profile (or as THIS GAME says) until the profile is updated.
- DSX 3.2 or later (DualSenseX) with incoming UDP turned on (it is off until you turn it on). CoDTriggers uses the
  port DSX shows (6969 unless you changed it).
- DSX's Controller Emulation set to Xbox 360. CoDTriggers reads L2 from that Xbox 360 controller.

SETUP
1. In DSX: turn on incoming UDP. Newer DSX builds also have Settings > Networking > Mod system, with switches for
   what mods may control (adaptive triggers, haptics and more): leave them on (they are on by default).
2. In DSX: set Controller Emulation to Xbox 360.
3. Close any other program that adds a virtual controller before you start the game, such as a game-streaming
   host (Sunshine, Steam Remote Play) left running. Several Call of Duty games read only the first controller
   Windows lists, and an idle virtual controller ahead of DSX's makes them ignore your DualSense.
4. Do the game's own steps under THIS GAME.
5. Unzip this folder anywhere and run CoDTriggers.exe, before or after starting the game. Leave its window open
   while you play. It prints what it found and the feel it is sending; close the window to stop.

COMMANDS
  CoDTriggers.exe              play: find the game and drive the triggers
  CoDTriggers.exe --list       show the game profile and whether it is ready
  CoDTriggers.exe --test       make R2 stiff for 3 seconds, then give the controller back to your DSX profile
  CoDTriggers.exe --try FEEL   hold one feel (for example auto, sniper, launcher) until you press Ctrl+C
  CoDTriggers.exe --watch 30   print what it reads from the game for 30 seconds, sending nothing

TUNING
Create CoDTriggers.json beside the exe to change the defaults, for example:
  { "audio_haptics": false, "controller": 0 }
Set "dsx_port" only if DSX's port file is missing: once set, CoDTriggers stops reading the port DSX reports.
"feels" overrides any feel by name: auto, burst, semi, pistol, shotgun, sniper, cannon, launcher, grenade, empty, none
and drive, and the weapon feels and empty also with _ads for aiming. Three feels belong to one game each: sniper_fixed
(Modern Warfare 3), mg_rockets (Black Ops) and rockets_mg (Advanced Warfare). Each is a pair of DSX trigger
instructions, left (L2) and right (R2), for example:
  { "feels": { "auto": { "left": ["FEEDBACK", 1, 6], "right": ["VIBRATION", 2, 8, 14] } } }

TROUBLESHOOTING
- Nothing happens: check DSX's incoming UDP and Controller Emulation, then run CoDTriggers.exe --test. If the
  test effect does not arrive, DSX is not listening on the port CoDTriggers uses.
- "cannot inspect it yet": the game is still starting; CoDTriggers keeps trying. If the game runs as
  administrator, run CoDTriggers as administrator too.
- The triggers stay on your DSX profile in play: run CoDTriggers.exe --watch 30 while you play and include its
  output in a report. A game update may have moved what it reads.

LICENSE
MIT License; see LICENSE. Copyright (c) 2026 Akshith 'Robin' Naidu (SKULLSHOCK3R).
