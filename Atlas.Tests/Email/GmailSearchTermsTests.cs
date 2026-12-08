using Atlas.Email.Providers;
using Xunit;

namespace Atlas.Tests.Email;

/// <summary>
/// The Gmail search terms GoogleMailProvider adds for FetchMessagesRequest.From and Words, so MaxCount applies to
/// matching mail. Without them a search fetched the newest MaxCount messages of any kind and filtered afterwards,
/// which on a busy mailbox covered only the last few weeks.
/// </summary>
public class GmailSearchTermsTests
{
    [Fact]
    public void Nothing_to_search_for_adds_nothing()
    {
        Assert.Null(GoogleMailProvider.SearchTerms(null, null));
        Assert.Null(GoogleMailProvider.SearchTerms("  ", ["", " ", "\""]));
    }

    [Fact]
    public void From_is_a_quoted_from_term() =>
        Assert.Equal("from:\"notification.intuit.com\"", GoogleMailProvider.SearchTerms(" notification.intuit.com ", null));

    [Fact]
    public void Each_word_must_be_in_the_subject_or_sender() =>
        Assert.Equal("{subject:\"Coastline\" from:\"Coastline\"} {subject:\"invoice\" from:\"invoice\"}",
            GoogleMailProvider.SearchTerms(null, ["Coastline", "invoice"]));

    [Fact]
    public void From_and_words_combine() =>
        Assert.Equal("from:\"rdense\" {subject:\"1067\" from:\"1067\"}", GoogleMailProvider.SearchTerms("rdense", ["1067"]));

    [Fact]
    public void Quotes_cannot_break_out_of_a_term() =>
        Assert.Equal("{subject:\"a OR b\" from:\"a OR b\"}", GoogleMailProvider.SearchTerms(null, ["a\" OR \"b"]));
}
