# SecondScreen (new Smart Component)

A **new** screen object for the station. It shows the virtual FlexPendant window
("ABB Robotics FlexPendant") on a tablet-style panel with an orange handle, inside the environment,
and lets you operate it with the VR controllers (EDU Tools > Activate VR).

Nothing that already exists is changed: not the FlexPendant, the controller, the robot program,
EDU Tools / RobotControl, or the existing station objects. The screen only reads the FlexPendant
window's image and sends your VR taps to it, just like clicking it on the desktop.

## Add it to the station
1. Keep the FlexPendant open (Controller tab > FlexPendant), not minimized.
2. Home tab > Import Library > Browse for Library... > `Components\SecondScreen.rslib`.
   RobotStudio asks whether to trust the library's code (it is unsigned): trust it.
3. Place it, e.g. X = 1080, Y = -750, Z = 1000 mm (in front of the table, facing -Y).
4. Save the station when you are happy with it. To remove it later, just delete the SecondScreen object.

## In VR
- Point + trigger: tap; hold the trigger and move to drag.
- Point + thumbstick up/down: scroll.
- Grip on the screen or handle: pick it up into that hand; grip again to put it down.

## Version 1.1.0 (16 Dec 2026): fixes for "the screen is black"
- The FlexPendant window is now recognised by its program (OmniCore `ABB.Robotics.Apps.Shell`,
  or IRC5 `Virtual FlexPendant.exe`). 1.0.1 took any window with "FlexPendant" in its title, so it
  showed a terminal window called "Flexpendant scene in robot environment" instead.
- The picture is drawn on both sides of the screen. In 1.0.1 the back was only the dark bezel,
  which looks like a black screen when the camera is behind it.
- The desktop 3D view is redrawn when a new picture arrives (as RobotStudio's own
  ApplicationWindowPanel does). Before, it could keep showing the first, nearly black placeholder.
- The screen shows a message instead of a plain dark rectangle while it waits for the FlexPendant.
- If Windows returns a black picture of the FlexPendant and the window is covered on the desktop,
  the screen now says so instead of showing the pixels of the window on top.
- Previous version: `previous_version_1.0.1\` (copy `SecondScreen.rslib` from there back to
  `Components\` to undo).

## Version 1.2.0 (16 Dec 2026): the Flexpendant scene as a hand-held pendant
The user calls this object the **Flexpendant scene**.

Like the real FlexPendant, it now has a red **emergency stop** on a white wing at the left and a black
**enabling device** bar along the right edge. Both act on the station's virtual controller through
RobotStudio's own virtual panel (the same calls as Controller tab > Control Panel).

| Controller | Action |
|---|---|
| Left grip on, or pointing at, the screen | Take it in the left hand. RobotStudio's and EDU Tools' VR menus are hidden while you hold it |
| Left grip (while holding) | Enabling device. Released = off; pressed lightly = **enabled** (bar turns green); squeezed fully = off (bar turns red) |
| Left X (while holding) | **Emergency stop**. When stopped, hold X for 2 s to release it and press Motors On |
| Left Y (while holding) | Put the screen down; the menus come back |
| Right trigger on the red button | Emergency stop; hold it 2 s to release |
| Right trigger / thumbstick on the picture | Tap / drag / scroll, as before |
| Right grip | Pick up or put down with the right hand (no safety functions) |

- After the left grip picks the screen up, the grip must be released once before it can enable. Then the bar turns amber until you release it.
- After squeezing fully, the grip stays off until it is released completely, like the real 3-position switch.
- The default thresholds are grip value 0.15 to 0.90 for "enabled" (`PendantSafety.cs`).
- The enabling device only matters when the controller is in **Manual** mode.
- While a left button is pressed, the guard (priority 0) marks the VR input as used. So RobotStudio's
  teleporter does not show its beam (left grip) or move you up or down (X / Y). The left thumbstick still
  walks and turns.
- **Meta (Oculus) runtime:** everything above works.
- **SteamVR:** RobotStudio does not pass the X button or the grip pressure of Quest controllers. Use the
  right trigger on the red button for the emergency stop; the grip is an on/off enabling device. The
  Output window says which runtime is in use when VR starts.
- Previous versions: `previous_version_1.1.0\` and `previous_version_1.0.1\`.

## Version 1.3.0 (16 Dec 2026): picture the right way up, handle on the left, held like a real pendant
- **Picture upside down: fixed.** Texture row 0 is the *top* image row: RobotStudio's own
  `MeshHelpers.AddRectangle` gives v = 0 to the far edge. Version 1.1/1.2 assumed the bottom.
- **Front faces the station camera.** The pendant is now designed in a "pendant frame": the component
  frame turned 180° about Z (`PendantToComponent` in `ScreenRuntime.cs`). The front, with the picture
  and the red button, faces the component's **+Y** side, which the saved desktop camera looks at. The
  instance's position in the station is unchanged.
- **Orange handle:** a vertical grip on the left edge (library: `SolidCylinder t="316,0,-110"`, r 12,
  h 220 mm). It used to be a stick under the bottom left corner.
- **Holding:**
  - **Left grip** on the scene, its handle, or pointing at it: the scene goes into the hand like the
    real FlexPendant. The hand is behind the lower left part (`HandInPendant`) and the screen is tilted
    back about 40° towards the eyes. `HoldTilt` adds to that.
  - **Right grip** close to the scene keeps its angle (to move it somewhere); by pointing, it comes
    into the hand by the orange handle.
- Previous version: `previous_version_1.2.0\`.

## Rebuild
`MSBuild SecondScreen.csproj /p:Configuration=Release` builds the DLL and writes `..\SecondScreen.rslib`.
Bump `AssemblyVersion` in `Properties\AssemblyInfo.cs` and restart RobotStudio before re-importing.
