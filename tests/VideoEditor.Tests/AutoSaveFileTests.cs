using VideoEditor.Core.Project;

namespace VideoEditor.Tests;

/// <summary>自動存檔的檔案：只刪自己的那一份，還沒還原的與別的程式寫的都要留著。</summary>
public sealed class AutoSaveFileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "VideoEditorAutoSaveTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string AutoSavePath => Path.Combine(_root, "autosave.vedit");

    /// <summary>寫入後指定修改時間，兩次寫入的時間才一定不同，不受檔案系統時間精度影響。</summary>
    private void WriteByOther(int minutesAgo)
    {
        ProjectSerializer.Save(new ProjectFile(), AutoSavePath);
        File.SetLastWriteTimeUtc(AutoSavePath, DateTime.UtcNow.AddMinutes(-minutesAgo));
    }

    [Fact]
    public void DeletesTheFileItWrote()
    {
        var file = new AutoSaveFile(AutoSavePath);
        file.Write(new ProjectFile());
        Assert.True(file.Exists);
        file.DeleteMine();
        Assert.False(file.Exists);
        Assert.False(file.WasRemoved);
    }

    [Fact]
    public void KeepsAFileThatWasNeverRestored()
    {
        // 還原途中關閉視窗，或另一個沒有變更的視窗每秒的檢查。
        WriteByOther(5);
        new AutoSaveFile(AutoSavePath).DeleteMine();
        Assert.True(File.Exists(AutoSavePath));
    }

    [Fact]
    public void KeepsTheFileAnotherProgramWroteOverItsOwn()
    {
        var file = new AutoSaveFile(AutoSavePath);
        file.Write(new ProjectFile());
        WriteByOther(5);
        file.DeleteMine();
        Assert.True(File.Exists(AutoSavePath));
    }

    [Fact]
    public void DeletesTheFileAfterRestoringIt()
    {
        WriteByOther(5);
        var file = new AutoSaveFile(AutoSavePath);
        file.Adopt(file.Stamp());
        file.DeleteMine();
        Assert.False(File.Exists(AutoSavePath));
    }

    [Fact]
    public void NoticesWhenItsFileWasRemovedByAnotherProgram()
    {
        var file = new AutoSaveFile(AutoSavePath);
        Assert.False(file.WasRemoved);
        file.Write(new ProjectFile());
        Assert.False(file.WasRemoved);
        new AutoSaveFile(AutoSavePath).Discard();
        Assert.True(file.WasRemoved);
        file.Write(new ProjectFile());
        Assert.False(file.WasRemoved);
    }

    [Fact]
    public void FailedWriteStillOwnsThePreviousFile()
    {
        var file = new AutoSaveFile(AutoSavePath);
        file.Write(new ProjectFile());
        // 同名的資料夾擋住 Save 要寫的暫存檔。
        Directory.CreateDirectory(AutoSavePath + ".tmp");
        Assert.ThrowsAny<Exception>(() => file.Write(new ProjectFile()));
        file.DeleteMine();
        Assert.False(File.Exists(AutoSavePath));
    }

    [Fact]
    public void FailedWriteWithNoFileLeftDoesNotAskForAnotherWrite()
    {
        var file = new AutoSaveFile(AutoSavePath);
        file.Write(new ProjectFile());
        File.Delete(AutoSavePath);
        Directory.CreateDirectory(AutoSavePath + ".tmp");
        Assert.ThrowsAny<Exception>(() => file.Write(new ProjectFile()));
        Assert.False(file.WasRemoved);
    }

    [Fact]
    public void UnrestoredFileIsKeptUnderAnotherNameAndCanBeOpened()
    {
        ProjectSerializer.Save(new ProjectFile { SourceProjectPath = "/projects/a.vedit" }, AutoSavePath);
        var file = new AutoSaveFile(AutoSavePath);
        var kept = file.SetAside(new DateTime(2026, 12, 22, 9, 5, 7));
        Assert.Equal(Path.Combine(_root, "autosave-20261222-090507-000.vedit"), kept);
        Assert.False(file.Exists);

        // 之後這次的自動存檔不會動到保留的那一份。
        file.Write(new ProjectFile());
        file.DeleteMine();
        Assert.Equal("/projects/a.vedit", ProjectSerializer.Load(kept!).File?.SourceProjectPath);
    }

    [Fact]
    public void RecognizesOnlyKeptFiles()
    {
        var file = new AutoSaveFile(AutoSavePath);
        file.Write(new ProjectFile());
        Assert.True(file.IsKept(file.SetAside(DateTime.Now)!));
        Assert.False(file.IsKept(AutoSavePath));
        Assert.False(file.IsKept(Path.Combine(_root, "旅行.vedit")));
        Assert.False(file.IsKept(Path.Combine(_root, "別的資料夾", "autosave-20261222-090507-000.vedit")));
    }

    [Fact]
    public void NothingToSetAsideWhenThereIsNoFile() =>
        Assert.Null(new AutoSaveFile(AutoSavePath).SetAside(DateTime.Now));
}
