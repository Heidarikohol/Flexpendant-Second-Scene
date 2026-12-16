# Flexpendant Second Scene

A hand-held FlexPendant inside the RobotStudio 3D world. You can pick it up and use it in VR, the same way you would hold the real teach pendant next to the real robot.

![The Flexpendant scene in the station](Components/FlexPendant_Second_Scene1.png)

![The Flexpendant scene next to the GoFa robot](Components/FlexPendant_Second_Scene2.png)

## What it is

RobotStudio already has a virtual FlexPendant, but it opens as a separate desktop window. When you
wear a VR headset you cannot see or touch that window. The **Flexpendant scene** solves that:

- It is a new object in the station: a tablet-shaped panel that shows the **live** FlexPendant picture.
- Like the real one, it has a **red emergency stop** on the left, a **black enabling device** on the
  right, and an **orange handle** on the left edge.
- In VR you can **tap, drag and scroll** on it, **hold it in your left hand**, press the **emergency
  stop**, and hold the **enabling device**.

The project it was made for is the station `Tasks_v1`:
- an ABB GoFa CRB 15000 robot with an OmniCore virtual controller,
- programmed with the FlexPendant Wizard app,
- used in VR through the EDU Tools add-in ("Activate VR") with a Meta Quest 3.

**Nothing that already existed was changed.** EDU Tools, RobotControl, the FlexPendant app, the
controller and the robot program are untouched. The scene only reads the FlexPendant's picture and
sends your taps to it, like clicking it with a mouse.

## Controls in VR

| You do | What happens |
|---|---|
| Point with the right controller and pull the trigger | Tap the FlexPendant screen (hold the trigger and move to drag) |
| Right thumbstick up / down while pointing at it | Scroll |
| Left grip on the scene (or on its orange handle, or pointing at it) | Take it in your left hand, held like a real FlexPendant. The VR menus are hidden while you hold it. |
| Left grip, pressed **lightly**, while holding | Enabling device **on**: the black bar turns green and the robot may move (Manual mode) |
| Left grip, released **or squeezed fully** | Enabling device **off** (the bar turns red when squeezed fully; release completely to start again) |
| Left X button while holding | **Emergency stop**. Hold X for 2 seconds to release it again. |
| Right trigger on the red button | Emergency stop (hold 2 seconds to release) |
| Left Y button while holding | Put the scene down; the VR menus come back |
| Right grip | Pick it up or move it with the right hand (no safety functions) |

## How it works

1. **Finding the FlexPendant.** The scene looks for the window that belongs to the FlexPendant
   program itself. It does not go by the window's title, so another window with "FlexPendant" in its
   name is never mistaken for it.
2. **Copying its picture.** About 15 times a second, Windows is asked to draw the FlexPendant window
   into an image. This works even when other windows cover it. The image is put on the panel as a
   texture.
3. **Touching it.** When you pull the trigger, the scene works out where your pointer hits the panel,
   converts that to a point on the FlexPendant window, and sends a touch or click there.
4. **Holding it.** While you hold it, the scene follows your controller. In the left hand it sits the
   way the real pendant does: your hand behind the lower left part, the screen tilted toward your
   eyes.
5. **Safety buttons.** The emergency stop and enabling device are connected to the station's virtual
   controller through RobotStudio's own control panel functions (the same ones as
   *Controller tab > Control Panel*). No extra login is needed.
6. **Three-position enabling device.** The left grip gives a value from 0 (released) to 1
   (squeezed fully):
   - Below 0.15 counts as released.
   - From 0.15 to 0.90 counts as enabled.
   - Above 0.90 counts as pushed through, and it stays off until you let go completely, like the real
     switch.
7. **Keeping other VR tools quiet.** While the scene is in your left hand, its buttons belong to the
   pendant. RobotStudio's teleport beam and EDU Tools' menus do not react to them, and the menus are
   hidden until you put the scene down. The left thumbstick still lets you walk and turn.

## How we built it

- It is a RobotStudio **Smart Component** with C# code (.NET Framework 4.8, RobotStudio 2025 SDK).
  The ABB LibraryCompiler packs it into one library file, `SecondScreen.rslib`, which the station
  links to.
- To fit in with RobotStudio's VR features, we studied how RobotStudio's own VR features behave:
  - its built-in window panel,
  - its VR menus,
  - the teleporter,
  - how it reads the Quest controller buttons.

  Then we added our input step in front of them instead of changing them.
- We built it in small versions and checked each one on the desktop before the next:
  1. **1.0:** the first panel, which showed only a black screen.
  2. **1.1:** fixed the black screen. It had picked the wrong window, it was seen from the back, and
     the view was not redrawn.
  3. **1.2:** added the emergency stop, the enabling device and the left-hand mode.
  4. **1.3:** turned the picture the right way up, put the handle on the left, and made it sit in the
     hand like the real pendant.
- The full technical history is in [`Components/SecondScreen/README.md`](Components/SecondScreen/README.md).

## What is in this repository

| Path | Contents |
|---|---|
| `Components/SecondScreen.rslib` | The ready-to-use library (what the station loads) |
| `Components/SecondScreen/` | Source code (`*.cs`), library definition (`SecondScreen.xml`), texts (`SecondScreen.en.xml`), project file, test script |
| `Station/` | The `Tasks_v1` RobotStudio station, with the Flexpendant scene placed next to the robot |
| `Components/FlexPendant_Second_Scene*.png` | Screenshots |

The virtual controller system (about 130 MB) is **not** included.

## Using it

1. Open the station `Station/Tasks_v1.rsstnx` in RobotStudio 2025. You can also add the scene to
   any station with *Home > Import Library > Components/SecondScreen.rslib*.
2. RobotStudio asks whether to trust the library's code. It is not signed, so choose to trust it.
3. Open the FlexPendant (*Controller tab > FlexPendant*). The scene shows it within a second or two.
4. Start VR with EDU Tools ("Activate VR").

To rebuild from source:
1. Install Visual Studio 2022 and the RobotStudio 2025 SDK.
2. Run `MSBuild Components/SecondScreen/SecondScreen.csproj /p:Configuration=Release`.
3. Raise the version number in `Properties/AssemblyInfo.cs` and restart RobotStudio, so it loads the
   new code.

## Good to know

- **Not tested in a headset yet.** Everything so far has been checked on the desktop only.
- **Meta (Oculus) runtime or SteamVR.** With the Meta runtime, all controls above work. Through
  SteamVR, RobotStudio does not pass the X button or the grip pressure:
  - use the right trigger on the red button for the emergency stop,
  - the grip then works as a simple on/off enabling device.

  RobotStudio's Output window says which runtime is in use when VR starts.
- **The enabling device only matters in Manual mode.** In Auto mode the controller ignores it.
- **Still to check in VR:**
  - Whether the two buttons on the robot arm obey the enabling device.
  - How to type numbers and location names in the Wizard. First check whether the FlexPendant shows
    its own keypad. If not, a VR keyboard on the scene is the planned next step.
- The scene is about 63 cm wide, larger than a real FlexPendant. It can be scaled down if needed.
