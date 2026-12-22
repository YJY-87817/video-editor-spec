using System.Globalization;
using VideoEditor.Core.Logging;

namespace VideoEditor.Core.Project;

/// <summary>
/// 自動存檔的檔案。同時開著的程式共用同一個路徑，所以記住「這個程式」最後寫入（或還原）的是哪一份，
/// 只刪除自己的那一份：別的程式寫的、或上次留下還沒還原的，都不能因為這個程式沒有變更就刪掉。
/// </summary>
public sealed class AutoSaveFile(string path)
{
    // 自己那一份的修改時間；沒有自己的檔案時是 null。別的程式覆蓋之後修改時間會不同。
    private DateTime? _mine;

    public string Path { get; } = path;

    public bool Exists => File.Exists(Path);

    /// <summary>自己的那一份不見了（被另一個程式刪除或移走）；還有沒存的變更時要重新寫一份。</summary>
    public bool WasRemoved => _mine != null && !Exists;

    /// <summary>目前檔案的識別，還原前先取得，還原成功後交給 <see cref="Adopt"/>。</summary>
    public DateTime Stamp() => File.GetLastWriteTimeUtc(Path);

    /// <summary>還原成功：那一份從此由這個程式負責刪除。</summary>
    public void Adopt(DateTime stamp) => _mine = stamp;

    /// <summary>寫入自動存檔。失敗時丟出 IOException 等例外，由呼叫端記錄。</summary>
    public void Write(ProjectFile project)
    {
        try
        {
            ProjectSerializer.Save(project, Path);
        }
        catch
        {
            // 先前那一份還在就仍由自己負責刪除；已經不在的話不再算「被移走」，免得呼叫端每秒重試。
            if (!Exists) _mine = null;
            throw;
        }
        _mine = Stamp();
    }

    /// <summary>已經存檔、沒有變更或正常關閉：只刪除自己的那一份。</summary>
    public void DeleteMine()
    {
        if (_mine is not { } mine) return;
        try
        {
            if (Exists && Stamp() == mine) File.Delete(Path);
            _mine = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("刪除自動存檔失敗", e);
        }
    }

    /// <summary>使用者選擇不還原：不管是誰寫的都刪除。</summary>
    public void Discard()
    {
        try
        {
            File.Delete(Path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("刪除自動存檔失敗", e);
        }
    }

    /// <summary>
    /// 還原沒有完成（取消或讀不到）：改名保留，免得被這次的自動存檔蓋掉。改名失敗（例如被防毒軟體鎖住）時改用複製。
    /// 回傳新的路徑；檔案不存在或兩者都失敗時為 null，失敗時 <see cref="Exists"/> 仍為 true，呼叫端要提醒使用者。
    /// </summary>
    public string? SetAside(DateTime now)
    {
        if (!Exists) return null;
        var kept = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path) ?? "",
            $"{System.IO.Path.GetFileNameWithoutExtension(Path)}-{now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)}{ProjectFile.Extension}");
        try
        {
            File.Move(Path, kept);
            return kept;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("沒有還原的自動存檔改名失敗，改用複製", e);
        }
        try
        {
            File.Copy(Path, kept);
            return kept;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("保留沒有還原的自動存檔失敗", e);
            return null;
        }
    }

    /// <summary>是不是 <see cref="SetAside"/> 改名保留的檔案：和自動存檔同一個資料夾，檔名是「autosave-日期時間.vedit」。</summary>
    public bool IsKept(string candidate)
    {
        var full = System.IO.Path.GetFullPath(candidate);
        return string.Equals(System.IO.Path.GetDirectoryName(full), System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path)), StringComparison.OrdinalIgnoreCase)
            && System.IO.Path.GetFileName(full).StartsWith(System.IO.Path.GetFileNameWithoutExtension(Path) + "-", StringComparison.OrdinalIgnoreCase);
    }
}
