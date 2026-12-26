using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

public class EditorViewModelTests
{
    private static T Sta<T>(Func<T> f)
    {
        T result = default!; Exception? err = null;
        var th = new Thread(() => { try { result = f(); } catch (Exception e) { err = e; } });
        th.SetApartmentState(ApartmentState.STA); th.Start(); th.Join();
        if (err != null) throw new Exception(err.ToString(), err);
        return result;
    }

    [Fact]
    public void Instrument_editor_edit_undo_copy_paste()
    {
        Sta(() =>
        {
            var vm = new InstrumentEditorViewModel { Grid = TempoGrid.Fixed(120, 4, 60_000) };
            int modified = 0;
            vm.Modified += () => modified++;
            vm.ActiveTrack = vm.Tracks.First(t => t.Instrument == InstrumentType.Guitar);

            vm.PushUndo();
            var n = vm.CreateNote(1000, 2, vm.DefaultNoteLengthMs(1000))!;
            Assert.Equal(125, n.DurationMs, 3);                 // one 1/16 at 120 BPM
            Assert.Single(vm.ActiveTrack!.Notes);
            Assert.True(modified > 0);

            // Click without change → undo entry dropped
            vm.PushUndo();
            Assert.True(vm.DiscardUndoIfUnchanged());

            vm.NudgeSelected(+1);
            Assert.Equal(1125, n.StartMs, 3);
            vm.ToggleHopoCommand.Execute(null);
            Assert.True(n.IsHopo);

            vm.CopySelected();
            vm.Seek(3000);
            vm.Paste();
            Assert.Equal(2, vm.ActiveTrack.Notes.Count);
            Assert.Contains(vm.ActiveTrack.Notes, x => Math.Abs(x.StartMs - 3000) < 0.01 && x.IsHopo);

            vm.UndoCommand.Execute(null);   // paste
            Assert.Single(vm.ActiveTrack.Notes);
            vm.UndoCommand.Execute(null);   // hopo
            Assert.False(vm.ActiveTrack.Notes[0].IsHopo);
            vm.RedoCommand.Execute(null);
            Assert.True(vm.ActiveTrack.Notes[0].IsHopo);
            return 0;
        });
    }

    [Fact]
    public void Piano_roll_lyric_editing_and_navigation()
    {
        Sta(() =>
        {
            var vm = new PianoRollViewModel { Grid = TempoGrid.Fixed(100, 4, 60_000) };
            vm.PushUndo();
            var a = vm.CreateNote(1000, 60, 200);
            var b = vm.CreateNote(2000, 62, 200);
            var c = vm.CreateNote(3000, 64, 200);
            Assert.Same(b, vm.NextNote(a, +1));
            Assert.Same(a, vm.NextNote(b, -1));
            Assert.Null(vm.NextNote(c, +1));

            vm.SetLyric(a, "ho-");
            vm.SetLyric(a, "ho-");            // unchanged → no extra undo
            Assert.Equal("ho-", a.Lyric);
            vm.UndoCommand.Execute(null);
            Assert.Equal("", vm.Notes.First(n => n.StartMs == 1000).Lyric);

            c = vm.Notes.First(n => n.StartMs == 3000);   // undo restored clones
            vm.ClearSelection(); c.IsSelected = true;
            vm.TransposeSelected(+12);
            Assert.Equal(76, c.Pitch);
            vm.TransposeSelected(+12);        // 88 > 84 → rejected
            Assert.Equal(76, c.Pitch);
            return 0;
        });
    }

    [Fact]
    public void Piano_roll_split_join_quantize_resize_and_voice_moves()
    {
        Sta(() =>
        {
            var vm = new PianoRollViewModel { Grid = TempoGrid.Fixed(120, 4, 60_000), SnapDivision = 16 };   // 1/16 = 125 ms
            vm.PushUndo();
            var a = vm.CreateNote(1000, 60, 1000);
            a.Lyric = "la";
            vm.ClearSelection(); a.IsSelected = true;

            // split at the cursor: first half keeps the lyric, second becomes "+"
            vm.Seek(1500);
            vm.SplitAtCursor();
            var parts = vm.Notes.OrderBy(n => n.StartMs).ToList();
            Assert.Equal(2, parts.Count);
            Assert.Equal("la", parts[0].Lyric);
            Assert.Equal(500, parts[0].DurationMs, 3);
            Assert.Equal(1500, parts[1].StartMs, 3);
            Assert.Equal("+", parts[1].Lyric);
            Assert.True(parts[1].IsSelected);

            // join them back
            foreach (var n in vm.Notes) n.IsSelected = true;
            vm.JoinSelected();
            Assert.Single(vm.Notes);
            Assert.Equal(1000, vm.Notes[0].DurationMs, 3);
            Assert.Equal("la", vm.Notes[0].Lyric);

            // resize by grid steps, then quantize an off-grid note
            var b = vm.Notes[0];
            vm.ClearSelection(); b.IsSelected = true;
            vm.ResizeSelected(+1);
            Assert.Equal(1125, b.DurationMs, 3);
            vm.ResizeSelected(-2);
            Assert.Equal(875, b.DurationMs, 3);
            b.StartMs = 1040; b.DurationMs = 300;
            vm.QuantizeSelected();
            Assert.Equal(1000, b.StartMs, 3);
            Assert.Equal(375, b.DurationMs, 3);          // end 1340 → 1375

            // selection navigation and voice moves
            vm.PushUndo();
            var c = vm.CreateNote(3000, 64, 200);
            vm.ClearSelection(); b.IsSelected = true;
            vm.SelectNext(+1);
            Assert.True(c.IsSelected); Assert.False(b.IsSelected);
            vm.MoveSelectedToVoice(VoiceId.Harmony2);
            Assert.Equal(VoiceId.Harmony2, c.Voice);
            Assert.True(vm.IsDualVoice);                 // the harmony became visible
            vm.UndoCommand.Execute(null);
            Assert.All(vm.Notes, n => Assert.Equal(VoiceId.Main, n.Voice));
            return 0;
        });
    }
}
