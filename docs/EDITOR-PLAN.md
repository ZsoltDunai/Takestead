# SteadyRec editor: plan

*Written, measured and reviewed on 29 December 2026. Nothing of it is built yet.*

The editor is for what people do with a screen recording: cut off the beginning and the end, take out mistakes, balance the
sound, point at something, and save. It is not a film studio: one row of pieces, no layers of video, no effects library.

![Draft of the window](pictures/6-editor-draft.png)

## 1. How it is used

1. After a recording, press **Edit** next to "Show in folder". Any earlier recording can be opened too.
2. The recording is one piece in the row. **Play** with Space, step picture by picture with the arrow keys.
3. **Split** (S) cuts at the red line. **Delete piece** (Del) takes a piece out, and the rest closes up. The ends of a piece
   can be dragged, also outwards again: nothing is ever lost.
4. Set the **sound** of each piece. With separate sound files, PC sound and microphone each have their own volume.
5. Add **zooms** and **captions** where they are needed.
6. **Save as new video**. The recording itself is never changed.

Every step can be undone. The edit is saved all the time in a small file next to the recording, so closing the window or a
crash loses nothing.

## 2. What it can do, and in which order

| Step | Contains | Done when |
|---|---|---|
| **E1 Cut** | Open, play, jump, split, delete, drag ends, change the order, undo, save as a new video | A recording with 20 cuts is saved with every cut on the exact picture, sound within 20 ms of the picture, no clicks. Playing over a cut shows no pause |
| **E2 Sound and camera** | Sound curves; volume per piece for PC sound and microphone; mute; fade in and out; camera kept apart: corner, size or hidden per piece; adding a second recording | Both sounds and the camera stay together with the picture through 20 cuts |
| **E3 Pointing** | Zoom to a part with a soft start and end; captions; covering something private with a solid box | What is shown while editing is the same as in the saved video, checked picture by picture |
| **E4 Quick save** | When only pieces were cut off or out: save without encoding again, in seconds. The beginning of a piece then moves to the next key picture, so up to 2 seconds more are cut off, never less; the window shows where. The end stays exact | An hour is saved in under a minute, and the pictures are identical to the recording |

E1 alone is already useful and is published by itself. Each later step is too.

**Perhaps later:** playing boring parts faster.

**Not planned:** several video rows, transitions, music library, effects, automatic subtitles, other video formats than MP4
with H.264 and AAC, an editor in the browser.

## 3. What was measured first

A small test program, built on SteadyRec's own engine, on this laptop (i7-6700HQ, Intel HD 530) with a two-minute 1920x1080
video at 30 fps and 8 Mbit/s:

| Question | Result | What follows |
|---|---|---|
| How fast can it jump to an exact picture? | 60 of 60 jumps exact; half of them within 60 ms, 95% within 100 ms, worst 190 ms | Dragging the red line can show the real picture |
| Jump only to a key picture (one every 2 s)? | 20 ms, one single time 520 ms | Used while dragging fast and for the strip of small pictures |
| How fast can it read? | about 490 pictures per second | Playing is no problem, 60 fps included |
| How fast is saving, with three cuts and drawing? | **6.5 to 8 times faster than real time**, processor about 25% | An hour takes about 9 minutes; at 60 fps probably twice that |
| Are the cuts exact? | Picture: yes. Sound: 0.04 ms off after three cuts | No tricks needed |
| Is the beginning of the sound complete after a jump? | No, up to 10 ms can be missing | Begin reading a little earlier and throw that away |
| The same with a file from another program (ffmpeg) | Sound 43 ms late: Windows ignores a correction that is stored in such files | The editor must read this correction (the "edit list") itself |
| How much is lost by encoding again? | similarity (SSIM) 0.997 of 1 | Not visible |
| Sound curve of two minutes | 0.5 s | Drawn while the window is already usable |

The video was made of artificial moving patterns. Real recordings should be measured again in E1.

## 4. How it is built

```
src/SteadyRec.Core/Editing/     the edit itself: pieces, times, undo, project file. No Windows calls, fully unit tested
src/SteadyRec.Editing/          reading, playing, saving, small pictures, sound curves
src/SteadyRec.App/Editor*       the window
```

It is part of the same program, so there is no second download. What exists already is used again: `CanvasRenderer` (fits,
scales and crops a part of a picture, which is also a zoom), `Mp4Writer`, `Mp4Pieces`, `SoundTrack`.

**The edit** is a list of pieces: which recording, from which to which picture, which volumes. It is never changed, only
replaced by a new list, so undo is simply the previous list. Zooms and captions belong to a place in the *recording*, not in
the result, so they stay where they belong when something before them is cut out.

**The project file** (`SteadyRec 2026-….edit.json`) holds that list and the names, lengths and sizes of the recordings, with
paths relative to itself.

**Playing.** The sound is the clock and the picture follows it. Two readers take turns: while one plays a piece, the other
already stands at the beginning of the next, because a jump can take 0.2 s and would be seen as a pause.

**Showing.** The picture is drawn into a `D3DImage`, so handles for zooms and captions can lie on top of it. A window of its
own inside the WPF window would be faster, but nothing could be drawn over it.

**Saving** uses the same drawing code as playing. Sound and picture are handed over together, about half a second ahead: in the
first measurement the encoder waited forever because the sound came later. A new file is written under another name and gets its
final name only when it is complete.

## 5. What the recorder needs for it

- **One switch "Record for editing"** instead of two hidden choices: PC sound, microphone and camera each as their own file.
  Otherwise they are mixed into the video, and no editor can take them apart again. It costs about 0.7 GB per hour for each sound.
  The sounds are already stored without the volume setting, so a microphone that was too quiet can still be corrected.
- The `.json` file next to the recording is then always written, with a version number.

## 6. How it is tested

- A test recording in which every picture carries its own number and every second has a flash and a beep. After saving, a
  program reads all numbers back: every kept picture is there once, in the right order, and every beep fits its flash.
- The edit itself (split, delete, drag, undo) with thousands of random steps: the pieces must always add up, and undoing
  everything must give the beginning again.
- What the window shows and what is saved are compared picture by picture.
- As with the recorder, test windows stay behind the user's own.

## 7. Review: what changed after checking the draft

| Problem found | Change |
|---|---|
| In the first draft of the quick save, cuts moved to the *nearest* key picture. That could bring back a second of what was cut out on purpose. | Pieces only ever get shorter, never longer. Possible because SteadyRec's recordings have no pictures that depend on later ones (checked with the Intel encoder; the quick save looks before it offers itself). |
| MP4 files can simply *hide* a part instead of removing it (an "edit list"). It is the fastest exact cut, but whoever gets the file can bring the hidden part back, such as a password on the screen. | Not used. What is cut out is really not in the saved file, and a test checks that. |
| The draft wanted to encode only around the cuts and copy the rest. Mixing two encodings in one file is fragile; LosslessCut calls its version of this experimental. | Dropped. Saving is fast enough to encode everything again, and E4 covers the simple case without any encoding. |
| Covering something private with a blur can sometimes be undone. | A solid box, not a blur. |
| Volume per sound looked like part of E1, but ordinary recordings have only one mixed sound. | Moved to E2, together with "Record for editing". For ordinary recordings there is one volume. |
| A cut in the middle of a sound clicks. | 5 ms fade at every cut. |
| Saving an already saved video again and again loses quality each time. | Always saved from the original recordings. The project file stays, so later changes start there. |
| Videos from phones and other programs can have changing frame rates, rotation, other formats, and the sound correction measured above. | E1 opens only SteadyRec's own recordings and says so plainly for everything else. Other files come with "adding a second recording" in E2. |
| Recordings of different sizes in one video. | The first one sets the size, the others are fitted in without stretching, as in the recorder. |
| The recording was moved or deleted. | The window asks where it is, and compares length and size before using it. |
| The disk fills up while saving. | Checked before and while saving. An incomplete file is deleted. |
| Zooming in cannot show more than was recorded: 2× on a Full HD recording is visibly softer. | Up to 3×, with a note from 2×. |

## 8. Risks

- **Playing smoothly inside WPF** is the least certain part and was not measured. E1 therefore starts with it: 60 fps for ten
  minutes on this laptop without lost pictures. If `D3DImage` cannot do that, the picture gets its own window, and the handles
  are drawn by the graphics chip.
- **Captions** need text drawn over the picture with transparent edges. Whether the graphics chip's video unit does this
  correctly is not known; the alternative is a small shader. Checked at the beginning of E3.
- **Other graphics chips** (NVIDIA, AMD, no hardware encoder) were not measured. Without one, saving can be slower than real time.

## 9. Why not just use an existing editor

Shotcut, OpenShot and LosslessCut are free, open source and good, and SteadyRec's recordings are ordinary MP4 files that open in
all of them. The reason for an own one is the short way: record, cut off both ends, done, with sounds and camera that
already fit together. Until E1 is finished, one of those is the recommendation.

## 10. Sources

- Jumping lands on a key picture, not on the exact one: https://learn.microsoft.com/en-us/windows/win32/api/mfreadwrite/nf-mfreadwrite-imfsourcereader-setcurrentposition
- Reading on to the exact picture: https://learn.microsoft.com/en-us/windows/win32/medfound/processing-media-data-with-the-source-reader
- `D3DImage`: https://learn.microsoft.com/dotnet/api/system.windows.interop.d3dimage
- Nothing can be drawn over a hosted window: https://learn.microsoft.com/en-us/archive/blogs/dwayneneed/mitigating-airspace-issues-in-wpf-applications
- LosslessCut on its smart cut: https://raw.githubusercontent.com/mifi/lossless-cut/master/docs/troubleshooting.md
