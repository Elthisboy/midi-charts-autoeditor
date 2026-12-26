using System.IO;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.ViewModels;
using Xunit;

namespace MidiLyricEditor.Tests;

/// <summary>End-to-end through the root ViewModel: the same path the UI takes.</summary>
public class MainViewModelTests
{
    private static T Sta<T>(Func<T> f)
    {
        T result = default!; Exception? err = null;
        var th = new Thread(() => { try { result = f(); } catch (Exception e) { err = e; } });
        th.SetApartmentState(ApartmentState.STA);
        th.Start(); th.Join();
        if (err is not null) throw new Exception(err.ToString(), err);
        return result;
    }

    private static string? FirstSongWithVocals() =>
        RoundTripTests.SampleSongs().Select(o => (string)o[0]).FirstOrDefault(p =>
        {
            var s = new MidiLyricService(); s.Load(p);
            return s.GetAllVoiceVocalNotes().Count(n => n.Voice == VoiceId.Main) > 10;
        });

    [Fact]
    public void Closing_the_song_goes_back_to_the_start_screen()
    {
        var mid = FirstSongWithVocals();
        if (mid is null) return;
        Sta(() =>
        {
            var vm = new MainViewModel();
            Assert.False(vm.CloseSongCommand.CanExecute(null));
            Assert.True(vm.LoadMidiFile(mid));
            Assert.True(vm.HasContent);
            Assert.NotEmpty(vm.Notes);
            Assert.True(vm.CloseSongCommand.CanExecute(null));
            vm.CloseSong();                                   // nothing changed: no question
            Assert.True(vm.HasNoContent);
            Assert.Empty(vm.Notes);
            Assert.Null(vm.LoadedFilePath);
            Assert.Equal("", vm.SongTitle);
            Assert.False(vm.CloseSongCommand.CanExecute(null));
            Assert.True(vm.LoadMidiFile(mid));                // and a song opens again as before
            Assert.NotEmpty(vm.Notes);
            return 0;
        });
    }

    [Fact]
    public void Show_folder_is_offered_only_with_a_song_open()
    {
        var mid = RoundTripTests.SampleSongs().Select(o => (string)o[0]).FirstOrDefault();
        if (mid is null) return;
        Sta(() =>
        {
            var vm = new MainViewModel();
            Assert.False(vm.ShowFolderCommand.CanExecute(null));     // nothing open yet
            Assert.True(vm.LoadMidiFile(mid));
            Assert.True(vm.ShowFolderCommand.CanExecute(null));      // (not executed: it would open an Explorer window)
            return 0;
        });
    }

    [Fact]
    public void Add_edit_and_save_then_reload_shows_the_changes()
    {
        var mid = FirstSongWithVocals();
        if (mid is null) return;
        var work = Path.Combine(Path.GetTempPath(), "mle_vm_" + Guid.NewGuid().ToString("N") + ".mid");
        File.Copy(mid, work);

        try
        {
            var (countBefore, edited, addedAt) = Sta(() =>
            {
                var vm = new MainViewModel();
                Assert.True(vm.LoadMidiFile(work));
                Assert.False(vm.IsDirty);
                int before = vm.Notes.Count;

                // Edit a lyric + its time through the grid row (what the DataGrid does)
                var row = vm.Events.Where(e => e.Voice == VoiceId.Main).Skip(3).First();
                vm.PushUndo("Cell Edit");
                row.Text = "editado";
                row.FormattedTime = "0:05.500";
                Assert.False(vm.DiscardUndoIfUnchanged());
                vm.NotifyNotesChanged();
                Assert.True(vm.IsDirty);

                // Add a note after the selected one
                vm.SelectedEvent = vm.Events.Where(e => e.Voice == VoiceId.Main).Last();
                vm.AddCommand.Execute(null);
                Assert.Equal(before + 1, vm.Notes.Count);
                vm.SelectedEvent!.Text = "nueva";
                double addedAt = vm.SelectedEvent.StartMs;

                // Undo/redo keeps the model consistent with the grid
                vm.UndoCommand.Execute(null);
                Assert.Equal(before, vm.Notes.Count);
                Assert.Equal(vm.Notes.Count, vm.Events.Count);
                vm.RedoCommand.Execute(null);
                Assert.Equal(before + 1, vm.Notes.Count);
                Assert.Contains(vm.Events, e => e.Text == "nueva");

                vm.SaveTo(null);
                Assert.False(vm.IsDirty);
                return (before, "editado", addedAt);
            });

            Assert.True(File.Exists(work + ".bak"));

            var reload = new MidiLyricService();
            reload.Load(work);
            var notes = reload.GetAllVoiceVocalNotes().Where(n => n.Voice == VoiceId.Main).ToList();
            Assert.Equal(countBefore + 1, reload.GetAllVoiceVocalNotes().Count);
            var e = notes.Single(n => n.Text == edited);
            Assert.InRange(e.StartMs, 5499, 5501);
            var a = notes.Single(n => n.Text == "nueva");
            Assert.InRange(a.StartMs, addedAt - 1, addedAt + 1);
        }
        finally
        {
            File.Delete(work);
            if (File.Exists(work + ".bak")) File.Delete(work + ".bak");
        }
    }

    [Fact]
    public void Piano_roll_edits_are_synced_into_the_model_and_saved()
    {
        var mid = FirstSongWithVocals();
        if (mid is null) return;
        var work = Path.Combine(Path.GetTempPath(), "mle_pr_" + Guid.NewGuid().ToString("N") + ".mid");
        File.Copy(mid, work);
        try
        {
            Sta(() =>
            {
                var vm = new MainViewModel();
                vm.LoadMidiFile(work);
                PianoRollViewModel? roll = null;
                vm.OpenMidiEditorRequested += r => roll = r;
                vm.OpenMidiEditorCommand.Execute(null);
                Assert.NotNull(roll);
                Assert.Equal(vm.Notes.Count, roll!.Notes.Count);
                Assert.True(roll.BeatsPerMinute > 0);

                // Simulate a user edit in the roll: move a note up 2 semitones and rename it
                var n = roll.Notes.First(x => x.Voice == VoiceId.Main);
                roll.PushUndo();
                n.Pitch += 2; n.Lyric = "roll";
                vm.SyncFromPianoRoll(roll.Notes);
                Assert.True(vm.IsDirty);
                Assert.Contains(vm.Events, e => e.Text == "roll" && e.Pitch == n.Pitch);
                vm.SaveTo(null);
                return 0;
            });

            var reload = new MidiLyricService();
            reload.Load(work);
            Assert.Contains(reload.GetAllVoiceVocalNotes(), x => x.Text == "roll");
        }
        finally
        {
            File.Delete(work);
            if (File.Exists(work + ".bak")) File.Delete(work + ".bak");
        }
    }
}
