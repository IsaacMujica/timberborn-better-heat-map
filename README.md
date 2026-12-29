# Better Heat Map

Better Heat Map is a Timberborn mod that shows where your beavers walk and how long their trips take, on maps in Better Maps.

[Steam Workshop page](https://steamcommunity.com/sharedfiles/filedetails/?id=3865821706) · [mod.io page](https://mod.io/g/timberborn/m/better-heat-map) · [All my Timberborn mods](https://github.com/IsaacMujica/timberborn-mods)

![Live traffic on the big map, with flow arrows](pictures/01-traffic.jpg)

## What it does for players

- See the busy tiles, ziplines and tubeways of your town.
- Find the places where a road is missing, and where beavers walk slowly.
- Follow one beaver: its trips, its home and work, and how it spends the day.
- See the longest ways to work, and get tips for shortening them.
- See what your farms, builders and haulers can reach.

## Requirements

- Timberborn 1.1.2.9 or newer
- [Better Maps](https://steamcommunity.com/sharedfiles/filedetails/?id=3863623641) 0.2.2.0 or newer
- [Harmony](https://steamcommunity.com/sharedfiles/filedetails/?id=3284904751) 2.4.1 or newer
- Optional: [Mod Settings](https://steamcommunity.com/sharedfiles/filedetails/?id=3283831040) 1.1.1 or newer, to change the settings from the main menu too

It only watches: it doesn't change what beavers do, and it saves nothing in your settlement. What it recorded starts again each time you load. You can remove it at any time, and your settlement loads as before.

## How it works

### Maps
Better Heat Map adds a group to the toolbar of Better Maps:

- **Live traffic:** the seconds beavers spent moving on each tile.
- **Walking, Ziplines, Tubeways:** each way of moving on its own map. Ziplines show for Folktails, tubeways for Iron Teeth.
- **Slow spots:** where beavers lose time against normal walking speed.
- **Road spots:** the busiest tiles that have no path.
- **Effect of ziplines:** the time that ziplines saved, compared with walking.
- **Tasks:** one map per kind of task, such as builders, haulers, gathering, planting, needs and workplaces.

Each map shows **Now** (movement fades by half every game hour) or **Since loading**. Blue is little and red is a lot. You can add flow arrows, a dot for each home, and lines for the ten worst ways to work.

![Road spots: busy tiles without a path](pictures/03-road-here.jpg)

![Ziplines of a Folktails town](pictures/04-ziplines.jpg)

![Tubeways of an Iron Teeth town](pictures/05-tubeways-it.jpg)

![The Tasks map](pictures/06-by-task.jpg)

### Follow one beaver
A box in a beaver's window shows the length of its way from home to work, how many of those trips it made, and its debuffs at work. The **Tracking** button beside it opens a window with its average and latest trips, the tasks it walks for, and its day split into work, travel, idle, sleep and other things. **Show on map** draws its trips on the big map. The tips are estimates from the trips it made.

![The Tracking window of one beaver, with its tips](pictures/02-tracking.jpg)

### City
**City** lists each district's averages, the worst ways to work, the homes farthest from food and water, and the five changes that would save the most time. They are estimates too.

![The city summary, with the worst ways to work and the top five suggestions](pictures/07-city.jpg)

### What buildings reach
- **Work ranges** of farms, foresters, gatherers, lumberjacks and others, with the targets that no building reaches.
- **Walking distance** from Builders' Huts, Hauling Posts and District Centers, measured the same way as the game does for its builders.

### Heat panel
Open it with the **Heat** button at the top right or with Ctrl+Shift+H. It has the same layers for the world view, and buttons to start again, to stop recording and to export. **Export** writes a CSV file and HTML pages to `Documents\Timberborn\Maps`.

### Recording
The mod reads a character's position before and after each move, and counts the time on the tile where the move ends. Moves on the same tile are added up first, so it does less work. Scans of the maps, fading and the city lists run on a second processor thread. Every 30th map result is also worked out on the game's own thread and compared, and a difference turns the second thread off until you quit.

The cost in FPS has not been measured for this mod alone.

## Settings

Every measure has its own switch, in the gear of the Better Maps toolbar and in Mod Settings. A measure that is off stops working, and its maps hide. With **Record movement** off, the mod takes its hooks out of the game's movement code.

![The switches of the mod in the gear of Better Maps](pictures/08-gear.jpg)

You can also set how fast the recorded heat fades and how strong its color is.

Launch options for checking: `-cityHeatMapHookTiming` writes the cost of recording to `Player.log`, and `-cityHeatMapTravelDebug` writes details of the walking distances.

## Build it yourself

You need PowerShell 7, the .NET SDK, your own copy of Timberborn, and Harmony and Better Maps from the Workshop. The files of the game and of those mods are not included here. The build runs offline and writes to `staging/`, never to the Mods folder.

```powershell
pwsh -File scripts/Build-Package.ps1 -GamePath "<your Timberborn folder>" -BetterMapsDll "<path>/TimberbornBetterMaps.dll"
```

To check the map logic without the game, run `dotnet run --project tests/HeatTests.csproj`. `scripts/render_heatmap.py` draws one page from several exported files.

## Report a problem

Post in the Discussions tab of the [Workshop page](https://steamcommunity.com/sharedfiles/filedetails/?id=3865821706) and attach your full log:

1. Close the game right after the problem happens, because the log is replaced each time the game starts.
2. Press Win+R, paste `%USERPROFILE%\AppData\LocalLow\Mechanistry\Timberborn` and press Enter.
3. Take `Player.log`, or `Player-prev.log` if you already restarted the game.
4. If the game showed an error window, also take the newest zip from `Documents\Timberborn\Error reports`.
5. Upload the files to a file host and paste the link in your post, with what you were doing and your mod list.

## About

- Version described: 0.3.3.4. The version history is in the Workshop page's Change Notes.
- Made with the help of AI: AI tools were used to write, test and document this mod.
- Licence: [MIT](LICENSE). You may reuse and change this code if you keep the copyright notice. It covers this repository only, not the game or other mods.
- This is a fan-made mod. It is not made or endorsed by Mechanistry.
