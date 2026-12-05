using Raval.Core.Access;
using Raval.Core.Settings;

namespace Raval.Modules.Forms.Model;

/// <summary>Settings of the forms module for the whole system (Administration → عملیات و پشتیبان → «فرم‌ها»).</summary>
[SettingsSection("forms", Perm.ManageSystem)]
public sealed class FormsSettings : IValidatedSettings
{
    /// <summary>The longest <see cref="CommentEditMinutes"/>: a week.</summary>
    public const int MaxCommentEditMinutes = 7 * 24 * 60;

    /// <summary>How long after writing a comment its author may still change its text, in minutes (0: comments are not
    /// edited). The texts an edit replaced stay readable in the comment's history.</summary>
    public int CommentEditMinutes { get; set; } = 60;

    public Dictionary<string, string[]> Validate() =>
        CommentEditMinutes is < 0 or > MaxCommentEditMinutes
            ? new() { ["commentEditMinutes"] = ["مهلت ویرایش نظر باید از ۰ تا ۱۰٬۰۸۰ دقیقه (یک هفته) باشد."] }
            : [];
}
