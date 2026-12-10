using Atlas.Email.Providers;
using Xunit;

namespace Atlas.Tests.Email;

/// <summary>
/// How GoogleMailProvider turns a folder name into a Gmail search: a system keyword in <c>q</c>, or a label by id in
/// <c>labelIds</c>. Label names used to go into <c>q</c> unquoted, so "All Mail" searched for a label "All" plus
/// the word "Mail" anywhere, and an unknown name searched anyway instead of failing.
/// </summary>
public class GmailFolderFilterTests
{
    private static readonly Dictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["INBOX"] = "INBOX",
        ["DRAFT"] = "DRAFT",
        ["Needs review"] = "Label_42",
        ["Clients/Acme"] = "Label_7",
    };

    [Theory]
    [InlineData("All Mail")]
    [InlineData("all mail")]
    [InlineData("[Gmail]/All Mail")]
    public void All_mail_leaves_out_spam_and_trash_as_gmail_does(string folder) =>
        Assert.Equal(("-in:spam -in:trash", null), GoogleMailProvider.FolderFilter(folder, Labels));

    [Fact]
    public void Anywhere_includes_spam_and_trash() =>
        Assert.Equal(("in:anywhere", null), GoogleMailProvider.FolderFilter("anywhere", Labels));

    [Theory]
    [InlineData("INBOX", "in:inbox")]
    [InlineData("Inbox", "in:inbox")]
    [InlineData("Sent", "in:sent")]
    [InlineData("TRASH", "in:trash")]
    public void System_folders_are_search_keywords(string folder, string op) =>
        Assert.Equal((op, null), GoogleMailProvider.FolderFilter(folder, Labels));

    [Theory]
    [InlineData("Needs review", "Label_42")]
    [InlineData("needs REVIEW", "Label_42")]
    [InlineData("Clients/Acme", "Label_7")]
    [InlineData("DRAFT", "DRAFT")]
    public void Labels_go_by_id_never_into_the_search(string folder, string id) =>
        Assert.Equal((null, id), GoogleMailProvider.FolderFilter(folder, Labels));

    [Fact]
    public void An_unknown_folder_is_an_error_not_a_search()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => GoogleMailProvider.FolderFilter("Coastline", Labels));
        Assert.Contains("\"Coastline\"", ex.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void No_folder_means_no_narrowing(string? folder) =>
        Assert.Equal((null, null), GoogleMailProvider.FolderFilter(folder, Labels));
}
