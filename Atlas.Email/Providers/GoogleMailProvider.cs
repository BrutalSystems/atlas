using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using System.Web;
using Atlas.Helpers;
using Microsoft.Extensions.Logging;
using Atlas.Email.Models;
using Atlas.Email.Settings;

namespace Atlas.Email.Providers;

/// <summary>
/// Google Gmail API implementation of the IMailProvider interface.
/// </summary>
public class GoogleMailProvider : IMailProvider
{
    private readonly ILogger<GoogleMailProvider> _logger = Logging.CreateLogger<GoogleMailProvider>();
    private readonly ApiCallExecutor _api = new ApiCallExecutor(Logging.CreateLogger<ApiCallExecutor>());
    private readonly HttpClient _httpClient = new HttpClient();
    private const string GmailApiBaseUrl = "https://gmail.googleapis.com/gmail/v1";
    private readonly IFolderCacheService _folderCache;
    private readonly GmailApiSettings gmailSettings;

    public GoogleMailProvider(MailSettings mailSettings, IFolderCacheService folderCache)
    {
        if (mailSettings is not GmailApiSettings settings)
        {
            throw new ArgumentException("Invalid settings type. Expected GmailApiSettings.", nameof(mailSettings));
        }

        gmailSettings = settings;
        _folderCache = folderCache;
    }

    public async Task<IEnumerable<MailMessage>> FetchMessagesAsync(FetchMessagesRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            _logger.LogDebug("Fetching messages since {Since} until {Until} for {Username} (max: {MaxCount})", request.Since, request.Until, gmailSettings.Username, request.MaxCount);

            var messages = request.CollectMessages ? new List<MailMessage>() : null;
            var collectedCount = 0;
            var sinceUnix = request.Since.ToUnixTimeSeconds();
            var query = $"after:{sinceUnix}";
            var (folderOperator, folderLabelId) = await ResolveFolderAsync(request.Folder, cancellationToken);
            if (folderOperator != null) query = $"{folderOperator} {query}";
            var searchTerms = SearchTerms(request.From, request.Words);
            if (searchTerms != null) query += $" {searchTerms}";

            if (request.Until.HasValue)
            {
                var untilUnix = request.Until.Value.ToUnixTimeSeconds();
                query += $" before:{untilUnix}";
            }

            string? pageToken = null;
            const int pageSize = 20;
            var totalFetched = 0;

            int processedMessages = 0;
            int totalMessages = await this.FetchMessagesCountAsync(request);

            _logger.LogDebug("------------ Total messages to process: {TotalMessages}", totalMessages);

            do
            {
                var listUrl = $"{GmailApiBaseUrl}/users/me/messages?q={HttpUtility.UrlEncode(query)}&maxResults={pageSize}";
                if (folderLabelId != null) listUrl += $"&labelIds={HttpUtility.UrlEncode(folderLabelId)}";
                if (!string.IsNullOrEmpty(pageToken))
                {
                    listUrl += $"&pageToken={pageToken}";
                }

                var listContent = await _api.ExecuteHttpAsync(
                    provider: "google",
                    operation: "Gmail.Messages.List",
                    limiterGroup: "list",
                    accountKey: gmailSettings.Username,
                    maxConcurrency: 2,
                    sendAsync: ct =>
                    {
                        var req = new HttpRequestMessage(HttpMethod.Get, listUrl);
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gmailSettings.AccessToken);
                        return _httpClient.SendAsync(req, ct);
                    },
                    parseAsync: async (response, ct) =>
                    {
                        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                        return doc.RootElement.Clone();
                    },
                    ensureSuccess: true,
                    cancellationToken: cancellationToken);

                if (!listContent.TryGetProperty("messages", out var messagesArray) || messagesArray.GetArrayLength() == 0)
                {
                    _logger.LogDebug("No more messages available");
                    break;
                }

                var tasks = new List<Task<MailMessage?>>();
                foreach (var msgElement in messagesArray.EnumerateArray())
                {
                    if (msgElement.TryGetProperty("id", out var messageId))
                    {
                        tasks.Add(GetMessageDetailsAsync(messageId.GetString()!, request.Folder, cancellationToken));
                    }
                }

                var messageResults = await Task.WhenAll(tasks);
                var validMessages = messageResults.Where(m => m != null).ToList();
                totalFetched += validMessages.Count;

                var filteredMessages = new List<MailMessage>();
                if (request.Filter != null)
                {
                    foreach (var message in validMessages)
                    {
                        if (message != null && await request.Filter(message, processedMessages++, totalMessages))
                        {
                            filteredMessages.Add(message);
                        }
                    }
                }
                else
                {
                    filteredMessages = validMessages!;
                }

                if (request.CollectMessages)
                {
                    messages!.AddRange(filteredMessages);
                }
                collectedCount += filteredMessages.Count;

                _logger.LogDebug("Page fetched: {PageSize} messages, {FilteredCount} passed filter, {TotalCount} total collected (target: {MaxCount})", validMessages.Count, filteredMessages.Count, collectedCount, request.MaxCount);

                if (collectedCount >= request.MaxCount)
                {
                    _logger.LogDebug("Reached max count of {MaxCount}, stopping pagination", request.MaxCount);
                    break;
                }

                pageToken = listContent.TryGetProperty("nextPageToken", out var token) ? token.GetString() : null;
            } while (!string.IsNullOrEmpty(pageToken));

            // One completion message across both modes, with Collected as a structured field.
            // A second, differently-worded line would make the same event look different per
            // provider in log search, silently breaking any saved query that matches on text.
            if (!request.CollectMessages)
            {
                _logger.LogInformation("Successfully fetched {Count} messages (from {TotalFetched} total) for {Username} (Collected={Collected})", collectedCount, totalFetched, gmailSettings.Username, false);
                return Enumerable.Empty<MailMessage>();
            }

            var finalMessages = messages!.OrderBy(m => m.ReceivedDate).Take(request.MaxCount).ToList();

            _logger.LogInformation("Successfully fetched {Count} messages (from {TotalFetched} total) for {Username} (Collected={Collected})", finalMessages.Count, totalFetched, gmailSettings.Username, true);

            return finalMessages;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch messages for {Username}", gmailSettings.Username);
            throw;
        }
    }

    public async Task<int> FetchMessagesCountAsync(FetchMessagesRequest request, CancellationToken cancellationToken = default)
    {
        var since = request.Since;
        var until = request.Until;
        var folder = request.Folder;

        try
        {
            var sinceUnix = since.ToUnixTimeSeconds();
            var query = $"after:{sinceUnix}";
            var (folderOperator, folderLabelId) = await ResolveFolderAsync(folder, cancellationToken);
            if (folderOperator != null) query = $"{folderOperator} {query}";
            var searchTerms = SearchTerms(request.From, request.Words);
            if (searchTerms != null) query += $" {searchTerms}";

            if (until.HasValue)
            {
                var untilUnix = until.Value.ToUnixTimeSeconds();
                query += $" before:{untilUnix}";
            }

            int pageSize = 500;
            string? pageToken = null;
            int totalCount = 0;
            do
            {
                var listUrl = $"{GmailApiBaseUrl}/users/me/messages?q={HttpUtility.UrlEncode(query)}&maxResults={pageSize}";
                if (folderLabelId != null) listUrl += $"&labelIds={HttpUtility.UrlEncode(folderLabelId)}";
                if (!string.IsNullOrEmpty(pageToken))
                {
                    listUrl += $"&pageToken={pageToken}";
                }

                var listContent = await _api.ExecuteHttpAsync(
                    provider: "google",
                    operation: "Gmail.Messages.ListCount",
                    limiterGroup: "list",
                    accountKey: gmailSettings.Username,
                    maxConcurrency: 2,
                    sendAsync: ct =>
                    {
                        var req = new HttpRequestMessage(HttpMethod.Get, listUrl);
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gmailSettings.AccessToken);
                        return _httpClient.SendAsync(req, ct);
                    },
                    parseAsync: async (response, ct) =>
                    {
                        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                        return doc.RootElement.Clone();
                    },
                    ensureSuccess: true,
                    cancellationToken: cancellationToken);

                if (!listContent.TryGetProperty("messages", out var messagesArray) || messagesArray.GetArrayLength() == 0)
                {
                    _logger.LogDebug("No more messages available");
                    return 0;
                }

                var cnt = messagesArray.GetArrayLength();
                totalCount += cnt;
                if (cnt < pageSize)
                {
                    break;
                }

                pageToken = listContent.TryGetProperty("nextPageToken", out var token) ? token.GetString() : null;
            } while (!string.IsNullOrEmpty(pageToken));

            return totalCount;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch messages for {Username}", gmailSettings.Username);
            throw;
        }
    }

    public async Task MoveMessageAsync(MailMessage emessage, string folderName, CancellationToken cancellationToken = default)
    {
        var messageId = emessage.MessageId;
        try
        {
            var (mustExist, removeFromOthers, parsedFolderName) = ParseFolderFlags(folderName);

            var labelId = await GetFolderIdAsync(parsedFolderName, cancellationToken);
            if (labelId != null && mustExist)
            {
                throw new InvalidOperationException($"Folder/label {parsedFolderName} does not exist");
            }

            if (labelId == null)
            {
                labelId = await this.CreateFolderAsync(parsedFolderName, cancellationToken);
            }

            var labelsToRemove = new List<string>();
            if (removeFromOthers)
            {
                var url = $"{GmailApiBaseUrl}/users/me/messages/{messageId}";

                var content = await _api.ExecuteHttpAsync<JsonElement>(
                    provider: "google",
                    operation: "Gmail.Messages.GetLabelsForMove",
                    limiterGroup: "get",
                    accountKey: gmailSettings.Username,
                    maxConcurrency: 20,
                    sendAsync: ct =>
                    {
                        var req = new HttpRequestMessage(HttpMethod.Get, url);
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gmailSettings.AccessToken);
                        return _httpClient.SendAsync(req, ct);
                    },
                    parseAsync: async (response, ct) =>
                    {
                        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                        return doc.RootElement.Clone();
                    },
                    ensureSuccess: true,
                    cancellationToken: cancellationToken);

                if (content.TryGetProperty("labelIds", out var labelIds))
                {
                    foreach (var label in labelIds.EnumerateArray())
                    {
                        var labelStr = label.GetString();
                        if (IsSystemLabel(labelStr ?? "", true))
                            continue;
                        if (!string.IsNullOrEmpty(labelStr) && labelStr != labelId)
                        {
                            labelsToRemove.Add(labelStr);
                        }
                    }
                }
                labelsToRemove.Add(emessage.Folders.FirstOrDefault()?.Name ?? "INBOX");
                
                if (labelsToRemove.Count > 0)
                {
                    await ModifyMessageLabelsAsync(messageId, new[] { labelId }, labelsToRemove.ToArray(), cancellationToken);
                }
            }
            else
            {
                labelsToRemove.Add(emessage.Folders.FirstOrDefault()?.Name ?? "INBOX");
            }

            await ModifyMessageLabelsAsync(messageId, new[] { labelId }, labelsToRemove.ToArray(), cancellationToken);

            _logger.LogInformation("Successfully moved message {MessageId} to folder {Folder} for {Username}", messageId, folderName, gmailSettings.Username);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to move message {MessageId} to folder {Folder} for {Username}", messageId, folderName, gmailSettings.Username);
            throw;
        }
    }

    public async Task DeleteMessageAsync(MailMessage emessage, CancellationToken cancellationToken = default)
    {
        var messageId = emessage.MessageId;
        try
        {
            var url = $"{GmailApiBaseUrl}/users/me/messages/{messageId}";

            await _api.ExecuteHttpAsync(
                provider: "google",
                operation: "Gmail.Messages.Delete",
                limiterGroup: "write",
                accountKey: gmailSettings.Username,
                maxConcurrency: 2,
                sendAsync: ct =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Delete, url);
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gmailSettings.AccessToken);
                    return _httpClient.SendAsync(req, ct);
                },
                parseAsync: (_, _) => Task.FromResult(true),
                ensureSuccess: true,
                cancellationToken: cancellationToken);

            _logger.LogInformation("Successfully deleted message {MessageId} for {Username}", messageId, gmailSettings.Username);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete message {MessageId} for {Username}", messageId, gmailSettings.Username);
            throw;
        }
    }

    public async Task MarkAsReadAsync(MailMessage emessage, CancellationToken cancellationToken = default)
    {
        var messageId = emessage.MessageId;
        await ModifyMessageLabelsAsync(messageId, null, new[] { "UNREAD" }, cancellationToken);
    }

    public async Task MarkAsUnreadAsync(MailMessage emessage, CancellationToken cancellationToken = default)
    {
        var messageId = emessage.MessageId;
        await ModifyMessageLabelsAsync(messageId, new[] { "UNREAD" }, null, cancellationToken);
    }

    public async Task ArchiveMessageAsync(MailMessage emessage, CancellationToken cancellationToken = default)
    {
        var messageId = emessage.MessageId;
        await ModifyMessageLabelsAsync(messageId, null, new[] { "INBOX" }, cancellationToken);
    }

    public async Task AddFlagAsync(MailMessage emessage, string flag, CancellationToken cancellationToken = default)
    {
        var messageId = emessage.MessageId;
        try
        {
            var labelId = await GetOrCreateLabelAsync(flag, cancellationToken);
            await ModifyMessageLabelsAsync(messageId, new[] { labelId }, null, cancellationToken);

            _logger.LogDebug("Successfully added flag {Flag} to message {MessageId} for {Username}", flag, messageId, gmailSettings.Username);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to add flag {Flag} to message {MessageId} for {Username}", flag, messageId, gmailSettings.Username);
            throw;
        }
    }

    public async Task RemoveFlagAsync(MailMessage emessage, string flag, CancellationToken cancellationToken = default)
    {
        var messageId = emessage.MessageId;
        try
        {
            var labelId = await GetFolderIdAsync(flag, cancellationToken);
            if (labelId != null)
            {
                await ModifyMessageLabelsAsync(messageId, null, new[] { labelId }, cancellationToken);
                _logger.LogDebug("Successfully removed flag {Flag} from message {MessageId} for {Username}", flag, messageId, gmailSettings.Username);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove flag {Flag} from message {MessageId} for {Username}", flag, messageId, gmailSettings.Username);
            throw;
        }
    }

    public async Task<string> CreateFolderAsync(string folderName, CancellationToken cancellationToken = default)
    {
        try
        {
            _logger.LogDebug("Creating label {FolderName} for {Username}", folderName, gmailSettings.Username);

            if (folderName.Contains('/'))
            {
                var parts = folderName.Split('/');
                var currentPath = "";

                for (int i = 0; i < parts.Length; i++)
                {
                    currentPath = i == 0 ? parts[i] : $"{currentPath}/{parts[i]}";

                    var existingLabelId = await GetFolderIdAsync(currentPath, cancellationToken);
                    if (existingLabelId == null)
                    {
                        await CreateSingleLabelAsync(currentPath, cancellationToken);
                        _logger.LogDebug("Created parent label {LabelPath} for {Username}", currentPath, gmailSettings.Username);
                    }
                }

                var finalLabelId = await GetFolderIdAsync(folderName, cancellationToken);
                if (finalLabelId == null)
                {
                    throw new InvalidOperationException($"Failed to retrieve ID for created label {folderName}");
                }

                return finalLabelId;
            }
            else
            {
                return await CreateSingleLabelAsync(folderName, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create label {FolderName} for {Username}", folderName, gmailSettings.Username);
            throw;
        }
    }

    private async Task<string> CreateSingleLabelAsync(string labelName, CancellationToken cancellationToken)
    {
        var url = $"{GmailApiBaseUrl}/users/me/labels";
        var labelRequest = new
        {
            name = labelName,
            labelListVisibility = "labelShow",
            messageListVisibility = "show",
        };

        var labelId = await _api.ExecuteHttpAsync(
            provider: "google",
            operation: "Gmail.Labels.Create",
            limiterGroup: "write",
            accountKey: gmailSettings.Username,
            maxConcurrency: 2,
            sendAsync: ct =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gmailSettings.AccessToken);
                req.Content = JsonContent.Create(labelRequest);
                return _httpClient.SendAsync(req, ct);
            },
            parseAsync: async (response, ct) =>
            {
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var id = doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                return string.IsNullOrWhiteSpace(id) ? throw new InvalidOperationException("Label ID not returned from API") : id;
            },
            ensureSuccess: true,
            cancellationToken: cancellationToken);

        if (string.IsNullOrEmpty(labelId))
        {
            throw new InvalidOperationException("Label ID was null");
        }

        _logger.LogInformation("Successfully created label {LabelName} with ID {LabelId} for {Username}", labelName, labelId, gmailSettings.Username);

        return labelId;
    }

    public async Task<IEnumerable<string>> GetFoldersAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var labelMap = await GetCachedLabelsAsync(cancellationToken);
            return labelMap.Keys.ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get labels for {Username}", gmailSettings.Username);
            throw;
        }
    }

    /// <summary>
    /// Gmail's All Mail view: everything except Spam and Trash. <c>in:anywhere</c> would include both.
    /// </summary>
    private const string AllMailOperator = "-in:spam -in:trash";

    /// <summary>
    /// Folder names that map to Gmail search operators rather than a label. "All Mail" (Gmail's own name for it, and the
    /// IMAP-style "[Gmail]/All Mail") leaves out Spam and Trash as Gmail does; "anywhere" includes them.
    /// </summary>
    private static readonly Dictionary<string, string> SystemFolderOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        ["inbox"] = "in:inbox", ["sent"] = "in:sent", ["spam"] = "in:spam", ["trash"] = "in:trash",
        ["drafts"] = "in:drafts", ["important"] = "in:important", ["starred"] = "in:starred",
        ["anywhere"] = "in:anywhere", ["all mail"] = AllMailOperator, ["[gmail]/all mail"] = AllMailOperator,
    };

    /// <summary>
    /// How a folder narrows a message search: a system keyword goes into the <c>q</c> search as an operator, and a
    /// label goes in the separate <c>labelIds</c> parameter by its id. A label is never written into <c>q</c> as
    /// <c>label:Name</c>: Gmail splits an unquoted name at its spaces, so "All Mail" or "Needs review" searched
    /// for a label "All" plus the word "Mail" anywhere in the message. A name that is neither is an error rather
    /// than a search that quietly matches the wrong mail. No folder means no narrowing.
    /// </summary>
    internal static (string? Operator, string? LabelId) FolderFilter(string? folder, IReadOnlyDictionary<string, string> labels)
    {
        if (string.IsNullOrEmpty(folder)) return (null, null);
        if (SystemFolderOperators.TryGetValue(folder, out var op)) return (op, null);
        if (labels.TryGetValue(folder, out var labelId)) return (null, labelId);
        throw new InvalidOperationException($"Gmail has no folder or label named \"{folder}\".");
    }

    private async Task<(string? Operator, string? LabelId)> ResolveFolderAsync(string? folder, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(folder) || SystemFolderOperators.ContainsKey(folder)) return FolderFilter(folder, EmptyLabels);
        var labels = await GetCachedLabelsAsync(cancellationToken);
        // A label made in Gmail since the cache filled isn't in it yet: ask Gmail once before calling it unknown.
        if (!labels.ContainsKey(folder)) labels = await GetCachedLabelsAsync(cancellationToken, refresh: true);
        return FolderFilter(folder, labels);
    }

    private static readonly Dictionary<string, string> EmptyLabels = new();

    /// <summary>
    /// The Gmail search terms for <see cref="FetchMessagesRequest.From"/> and <see cref="FetchMessagesRequest.Words"/>:
    /// <c>from:"x"</c>, and for each word <c>{subject:"w" from:"w"}</c> (braces are Gmail's OR), so every word must be in
    /// the subject or the sender. Gmail matches whole words, not substrings. Quotes are dropped from the values so a
    /// value can't end its own quoted term. Null when there is nothing to search for.
    /// </summary>
    internal static string? SearchTerms(string? from, IReadOnlyList<string>? words)
    {
        static string Q(string v) => "\"" + v.Replace("\"", "").Trim() + "\"";
        var terms = new List<string>();
        if (!string.IsNullOrWhiteSpace(from) && from.Replace("\"", "").Trim().Length > 0) terms.Add($"from:{Q(from)}");
        foreach (var w in words ?? [])
        {
            if (string.IsNullOrWhiteSpace(w) || w.Replace("\"", "").Trim().Length == 0) continue;
            terms.Add($"{{subject:{Q(w)} from:{Q(w)}}}");
        }
        return terms.Count == 0 ? null : string.Join(' ', terms);
    }

    public async Task<string?> GetFolderIdAsync(string folderName, CancellationToken cancellationToken = default)
    {
        try
        {
            var labelMap = await GetCachedLabelsAsync(cancellationToken);

            if (labelMap.TryGetValue(folderName, out var labelId))
            {
                return labelId;
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get folder {FolderName} for {Username}", folderName, gmailSettings.Username);
            throw;
        }
    }

    public async Task<MailFolderStats> GetFolderStatsAsync(string folderName, CancellationToken cancellationToken = default)
    {
        var labelId = await GetFolderIdAsync(folderName, cancellationToken);
        if (string.IsNullOrEmpty(labelId))
            return new MailFolderStats { FolderName = folderName };

        var url = $"{GmailApiBaseUrl}/users/me/labels/{labelId}";
        var result = await _api.ExecuteHttpAsync(
            provider: "google",
            operation: "Gmail.Labels.Get",
            limiterGroup: "get",
            accountKey: gmailSettings.Username,
            maxConcurrency: 20,
            sendAsync: ct =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gmailSettings.AccessToken);
                return _httpClient.SendAsync(req, ct);
            },
            parseAsync: async (response, ct) =>
            {
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                return doc.RootElement.Clone();
            },
            ensureSuccess: true,
            cancellationToken: cancellationToken);

        return new MailFolderStats
        {
            FolderName = folderName,
            TotalCount = result.TryGetProperty("messagesTotal", out var t) ? t.GetInt32() : 0,
            UnreadCount = result.TryGetProperty("messagesUnread", out var u) ? u.GetInt32() : 0,
        };
    }

    public async Task<MailFolderStats> GetRecentFolderStatsAsync(string folderName, int days, string? timeZoneId = null, CancellationToken cancellationToken = default)
     {
        var labelId = await GetFolderIdAsync(folderName, cancellationToken);
        if (string.IsNullOrEmpty(labelId))
            return new MailFolderStats { FolderName = folderName };

        var since = RecentWindow.Since(days, timeZoneId).ToUnixTimeSeconds();
        var total = await GetMessageCountAsync($"after:{since}", labelId, cancellationToken);
        var unread = await GetMessageCountAsync($"is:unread after:{since}", labelId, cancellationToken);
        return new MailFolderStats { FolderName = folderName, TotalCount = total, UnreadCount = unread };
    }

    // labelId is passed as the dedicated labelIds= list parameter, not folded into `query` as
    // "in:{labelId}" -- the in:/label: search operators expect a label *name* (or a recognized
    // system keyword like INBOX/UNREAD, which is why this worked for system folders only), and
    // silently match nothing against a custom label's opaque id (e.g. "Label_123456789").
    private async Task<int> GetMessageCountAsync(string query, string? labelId, CancellationToken cancellationToken)
    {
        var count = 0;
        string? pageToken = null;
        do
        {
            var url = $"{GmailApiBaseUrl}/users/me/messages?q={HttpUtility.UrlEncode(query)}&maxResults=500";
            if (!string.IsNullOrEmpty(labelId)) url += $"&labelIds={HttpUtility.UrlEncode(labelId)}";
            if (pageToken != null) url += $"&pageToken={pageToken}";

            var page = await _api.ExecuteHttpAsync(
                provider: "google",
                operation: "Gmail.Messages.Count",
                limiterGroup: "list",
                accountKey: gmailSettings.Username,
                maxConcurrency: 2,
                sendAsync: ct =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gmailSettings.AccessToken);
                    return _httpClient.SendAsync(req, ct);
                },
                parseAsync: async (response, ct) =>
                {
                    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                    return doc.RootElement.Clone();
                },
                ensureSuccess: true,
                cancellationToken: cancellationToken);

            if (page.TryGetProperty("messages", out var messages))
                count += messages.GetArrayLength();

            pageToken = page.TryGetProperty("nextPageToken", out var next) ? next.GetString() : null;
        }
        while (pageToken != null);

        return count;
    }

    public async Task<MailSettings> RefreshTokenAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(gmailSettings.RefreshToken))
        {
            throw new InvalidOperationException("No refresh token available");
        }

        try
        {
            _logger.LogDebug("Refreshing access token for {Username}", gmailSettings.Username);

            var parameters = new Dictionary<string, string>
            {
                { "client_id", gmailSettings.ClientId },
                { "client_secret", gmailSettings.ClientSecret },
                { "refresh_token", gmailSettings.RefreshToken },
                { "grant_type", "refresh_token" },
            };

            var content = new FormUrlEncodedContent(parameters);
            var response = await _httpClient.PostAsync("https://oauth2.googleapis.com/token", content, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Token refresh failed for {Username}: {Error}", gmailSettings.Username, error);
                throw new InvalidOperationException($"Token refresh failed: {error}");
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            var tokenData = JsonSerializer.Deserialize<JsonElement>(json);

            gmailSettings.AccessToken = tokenData.GetProperty("access_token").GetString() ?? "";
            gmailSettings.RefreshToken = tokenData.TryGetProperty("refresh_token", out var rt) && rt.GetString() != null ? rt.GetString()! : gmailSettings.RefreshToken;
            // The provider says what the token still covers: contacts the person removed at the provider drop out here.
            if (tokenData.TryGetProperty("scope", out var scope) && scope.GetString() is { Length: > 0 } granted) gmailSettings.GrantedScopes = granted;
            gmailSettings.TokenExpiry = DateTime.UtcNow.AddSeconds(tokenData.GetProperty("expires_in").GetInt32());

            _logger.LogInformation("Successfully refreshed token for {Username}", gmailSettings.Username);

            return gmailSettings;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to refresh token for {Username}", gmailSettings.Username);
            throw;
        }
    }

    public async Task<ConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var url = $"{GmailApiBaseUrl}/users/me/profile";

            var (statusCode, body) = await _api.ExecuteHttpAsync(
                provider: "google",
                operation: "Gmail.Profile",
                limiterGroup: "profile",
                accountKey: gmailSettings.Username,
                maxConcurrency: 2,
                sendAsync: ct =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gmailSettings.AccessToken);
                    return _httpClient.SendAsync(request, ct);
                },
                parseAsync: async (response, ct) =>
                {
                    var text = await response.Content.ReadAsStringAsync(ct);
                    return ((int)response.StatusCode, text);
                },
                ensureSuccess: false,
                cancellationToken: cancellationToken);

            if (statusCode < 200 || statusCode >= 300)
            {
                return new ConnectionTestResult
                {
                    Success = false,
                    ErrorMessage = $"Authentication failed: {(HttpStatusCode)statusCode}",
                    Details = body,
                };
            }

            var userProfile = JsonSerializer.Deserialize<JsonElement>(body);
            var emailAddress = userProfile.TryGetProperty("emailAddress", out var email) ? email.GetString() : "Unknown";

            _logger.LogInformation("Gmail connection test successful for {EmailAddress}", emailAddress);

            return new ConnectionTestResult
            {
                Success = true,
                Details = $"Successfully connected as {emailAddress}",
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gmail connection test failed for {Username}", gmailSettings.Username);

            return new ConnectionTestResult
            {
                Success = false,
                ErrorMessage = ex.Message,
                Details = ex.ToString(),
            };
        }
    }

    // ----- Private Helper Methods

    private (bool mustExist, bool removeFromOthers, string folderName) ParseFolderFlags(string folderName)
    {
        bool mustExist = false;
        bool removeFromOthers = false;

        while (folderName.Length > 0 && (folderName.EndsWith('!') || folderName.EndsWith('#')))
        {
            var lastChar = folderName[^1];
            if (lastChar == '!')
            {
                mustExist = true;
            }
            else if (lastChar == '#')
            {
                removeFromOthers = true;
            }

            folderName = folderName[..^1];
        }

        return (mustExist, removeFromOthers, folderName);
    }

    private async Task<MailMessage?> GetMessageDetailsAsync(string messageId, string? folderName, CancellationToken cancellationToken)
    {
        try
        {
            var url = $"{GmailApiBaseUrl}/users/me/messages/{messageId}";

            var content = await _api.ExecuteHttpAsync<JsonElement?>(
                provider: "google",
                operation: "Gmail.Messages.Get",
                limiterGroup: "get",
                accountKey: gmailSettings.Username,
                maxConcurrency: 20,
                sendAsync: ct =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gmailSettings.AccessToken);
                    return _httpClient.SendAsync(req, ct);
                },
                parseAsync: async (response, ct) =>
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        var body = await response.Content.ReadAsStringAsync(ct);
                        var snippet = string.IsNullOrWhiteSpace(body) ? "" : (body.Length <= 500 ? body : body.Substring(0, 500));
                        _logger.LogWarning("Failed to get message details for {MessageId}: {StatusCode}. Body: {BodySnippet}", messageId, response.StatusCode, snippet);
                        return null;
                    }

                    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                    return doc.RootElement.Clone();
                },
                ensureSuccess: false,
                cancellationToken: cancellationToken);

            var result = content.HasValue ? ConvertToMailMessage(content.Value) : null;
            if (result != null && folderName != null)
            {
                result.Folders.Add(new EmailFolder { Name = folderName });
            }
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get message details for {MessageId}", messageId);
            return null;
        }
    }

    private MailMessage ConvertToMailMessage(JsonElement msgElement)
    {
        var messageId = msgElement.TryGetProperty("id", out var id) ? id.GetString() ?? string.Empty : string.Empty;

        var receivedDate = DateTimeOffset.MinValue;
        var subject = string.Empty;
        var fromName = string.Empty;
        var fromEmail = string.Empty;
        var fromDomain = string.Empty;
        var fromFull = string.Empty;
        var toList = new List<string>();
        var isRead = true;
        var hasAttachments = false;
        var body = string.Empty;

        if (msgElement.TryGetProperty("payload", out var payload))
        {
            if (payload.TryGetProperty("headers", out var headers))
            {
                foreach (var header in headers.EnumerateArray())
                {
                    if (header.TryGetProperty("name", out var headerName) && header.TryGetProperty("value", out var headerValue))
                    {
                        var name = headerName.GetString();
                        var value = headerValue.GetString();

                        switch (name?.ToLower())
                        {
                            case "subject":
                                subject = value ?? string.Empty;
                                break;
                            case "from":
                                fromFull = value ?? string.Empty;
                                ParseFromField(fromFull, out fromName, out fromEmail, out fromDomain);
                                break;
                            case "to":
                                if (!string.IsNullOrEmpty(value))
                                {
                                    toList.AddRange(ParseEmailAddresses(value));
                                }
                                break;
                            case "date":
                                var dateValue = value;
                                // Strip trailing timezone name in parentheses, e.g. "+0000 (UTC)"
                                if (dateValue != null)
                                {
                                    var parenIdx = dateValue.LastIndexOf('(');
                                    if (parenIdx > 0) dateValue = dateValue[..parenIdx].TrimEnd();
                                }
                                if (DateTimeOffset.TryParse(dateValue, out var parsedDate))
                                {
                                    receivedDate = parsedDate;
                                }
                                break;
                        }
                    }
                }
            }

            body = ExtractBodyFromPayload(payload);
            hasAttachments = HasAttachments(payload);
        }

        if (msgElement.TryGetProperty("labelIds", out var labelIds))
        {
            isRead = !labelIds.EnumerateArray().Any(l => l.GetString() == "UNREAD");
        }

        var flags = new List<string>();
        if (msgElement.TryGetProperty("labelIds", out var labels))
        {
            foreach (var label in labels.EnumerateArray())
            {
                var labelStr = label.GetString();
                if (!string.IsNullOrEmpty(labelStr) && !IsSystemLabel(labelStr))
                {
                    flags.Add(labelStr);
                }
            }
        }

        return new MailMessage
        {
            MessageId = messageId,
            From = fromFull,
            FromName = fromName,
            FromEmail = fromEmail,
            FromDomain = fromDomain,
            To = toList,
            Subject = subject,
            Body = body,
            ReceivedDate = receivedDate,
            IsRead = isRead,
            HasAttachments = hasAttachments,
            Flags = flags,
            SourceLink = $"https://mail.google.com/mail/u/0/#inbox/{messageId}",
        };
    }

    private string ExtractBodyFromPayload(JsonElement payload)
    {
        if (payload.TryGetProperty("body", out var body) && body.TryGetProperty("data", out var data))
        {
            var encodedBody = data.GetString();
            if (!string.IsNullOrEmpty(encodedBody))
            {
                return DecodeBase64Url(encodedBody);
            }
        }

        if (payload.TryGetProperty("parts", out var parts))
        {
            return ExtractBodyFromParts(parts);
        }

        return string.Empty;
    }

    private string ExtractBodyFromParts(JsonElement parts)
    {
        var textPlain = string.Empty;
        var textHtml = string.Empty;

        foreach (var part in parts.EnumerateArray())
        {
            var mimeType = part.TryGetProperty("mimeType", out var mt) ? mt.GetString() : string.Empty;

            if (part.TryGetProperty("body", out var body) && body.TryGetProperty("data", out var data))
            {
                var encodedBody = data.GetString();
                if (!string.IsNullOrEmpty(encodedBody))
                {
                    var decodedBody = DecodeBase64Url(encodedBody);

                    if (mimeType == "text/plain")
                    {
                        textPlain = decodedBody;
                    }
                    else if (mimeType == "text/html")
                    {
                        textHtml = decodedBody;
                    }
                }
            }

            if (part.TryGetProperty("parts", out var nestedParts))
            {
                var nestedBody = ExtractBodyFromParts(nestedParts);
                if (!string.IsNullOrEmpty(nestedBody))
                {
                    if (string.IsNullOrEmpty(textPlain) && !nestedBody.Contains("<html"))
                    {
                        textPlain = nestedBody;
                    }
                    else if (string.IsNullOrEmpty(textHtml))
                    {
                        textHtml = nestedBody;
                    }
                }
            }
        }

        if (string.IsNullOrEmpty(textPlain))
            return textHtml;
        if (string.IsNullOrEmpty(textHtml))
            return textPlain;

        if (IsPlainTextFallbackMessage(textPlain))
            return textHtml;

        return textPlain;
    }

    private bool IsPlainTextFallbackMessage(string plainText)
    {
        if (string.IsNullOrWhiteSpace(plainText))
            return true;

        var text = plainText.Trim().ToLower();

        var fallbackPhrases = new[]
        {
            "html email", "html version", "html-only", "view this email in your browser",
            "email client does not support", "client does not support html", "enable html",
            "cannot display html", "plain text version", "not supported",
        };

        if (text.Length < 100 && fallbackPhrases.Any(phrase => text.Contains(phrase)))
        {
            return true;
        }

        if (text.Length < 200 && fallbackPhrases.Any(phrase => text.Contains(phrase)))
        {
            var sentenceCount = text.Count(c => c == '.' || c == '!' || c == '?');
            if (sentenceCount <= 2)
            {
                return true;
            }
        }

        return false;
    }

    public async Task<IReadOnlyList<MailAttachment>> GetAttachmentsAsync(MailMessage message, CancellationToken cancellationToken = default)
    {
        var json = await GetMessageJsonAsync(message.MessageId, cancellationToken)
                   ?? throw new InvalidOperationException($"Message {message.MessageId} not found");
        return AttachmentParts(json).Select(p => p.Attachment).ToList();
    }

    public async Task<byte[]?> GetAttachmentContentAsync(MailMessage message, string attachmentId, CancellationToken cancellationToken = default)
    {
        var json = await GetMessageJsonAsync(message.MessageId, cancellationToken)
                   ?? throw new InvalidOperationException($"Message {message.MessageId} not found");
        var part = AttachmentParts(json).FirstOrDefault(p => p.Attachment.Id == attachmentId);
        if (part.Body.ValueKind == JsonValueKind.Undefined) return null;

        // Small parts come with their data; the rest are fetched by Gmail's attachmentId, which is only good for this
        // fetch of the message (it changes every time), so it's never what callers hold on to.
        if (part.Body.TryGetProperty("data", out var data) && data.GetString() is { Length: > 0 } inline)
            return DecodeBase64UrlBytes(inline);
        if (!part.Body.TryGetProperty("attachmentId", out var gmailId)) return [];

        var url = $"{GmailApiBaseUrl}/users/me/messages/{message.MessageId}/attachments/{gmailId.GetString()}";
        var content = await _api.ExecuteHttpAsync<JsonElement?>(
            provider: "google",
            operation: "Gmail.Attachments.Get",
            limiterGroup: "get",
            accountKey: gmailSettings.Username,
            maxConcurrency: 20,
            sendAsync: ct =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gmailSettings.AccessToken);
                return _httpClient.SendAsync(req, ct);
            },
            parseAsync: async (response, ct) =>
            {
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                return doc.RootElement.Clone();
            },
            ensureSuccess: true,
            cancellationToken: cancellationToken);

        return content?.TryGetProperty("data", out var bytes) == true ? DecodeBase64UrlBytes(bytes.GetString() ?? "") : [];
    }

    private async Task<JsonElement?> GetMessageJsonAsync(string messageId, CancellationToken cancellationToken)
    {
        var url = $"{GmailApiBaseUrl}/users/me/messages/{messageId}?format=full";
        return await _api.ExecuteHttpAsync<JsonElement?>(
            provider: "google",
            operation: "Gmail.Messages.Get",
            limiterGroup: "get",
            accountKey: gmailSettings.Username,
            maxConcurrency: 20,
            sendAsync: ct =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gmailSettings.AccessToken);
                return _httpClient.SendAsync(req, ct);
            },
            parseAsync: async (response, ct) =>
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                response.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                return doc.RootElement.Clone();
            },
            ensureSuccess: false,
            cancellationToken: cancellationToken);
    }

    /// <summary>Every part of the message with a file name or an attachmentId, the top-level payload included (a message
    /// that is just a file), keyed by MIME part id.</summary>
    internal static IEnumerable<(MailAttachment Attachment, JsonElement Body)> AttachmentParts(JsonElement message)
    {
        if (!message.TryGetProperty("payload", out var payload)) yield break;
        var pending = new Stack<JsonElement>([payload]);
        while (pending.Count > 0)
        {
            var part = pending.Pop();
            if (part.TryGetProperty("parts", out var children))
                foreach (var child in children.EnumerateArray().Reverse()) pending.Push(child);

            var fileName = part.TryGetProperty("filename", out var f) ? f.GetString() ?? "" : "";
            part.TryGetProperty("body", out var body);
            var hasId = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("attachmentId", out _);
            if (fileName.Length == 0 && !hasId) continue;

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (part.TryGetProperty("headers", out var hs))
                foreach (var h in hs.EnumerateArray())
                    headers.TryAdd(h.GetProperty("name").GetString() ?? "", h.GetProperty("value").GetString() ?? "");
            var disposition = headers.GetValueOrDefault("Content-Disposition") ?? "";

            yield return (new MailAttachment
            {
                // The top-level payload's partId is empty; callers pass the id back, so give it a name.
                Id = part.TryGetProperty("partId", out var pid) && pid.GetString() is { Length: > 0 } partId ? partId : "root",
                FileName = fileName.Length > 0 ? fileName : "attachment",
                ContentType = part.TryGetProperty("mimeType", out var mt) ? mt.GetString() ?? "application/octet-stream" : "application/octet-stream",
                Size = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("size", out var size) ? size.GetInt64() : 0,
                IsInline = disposition.StartsWith("inline", StringComparison.OrdinalIgnoreCase)
                           || (disposition.Length == 0 && headers.ContainsKey("Content-ID")),
            }, body);
        }
    }

    private static byte[] DecodeBase64UrlBytes(string base64Url)
    {
        var base64 = base64Url.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '='));
    }

    private string DecodeBase64Url(string base64Url)
    {
        try
        {
            var base64 = base64Url.Replace('-', '+').Replace('_', '/');

            switch (base64.Length % 4)
            {
                case 2: base64 += "=="; break;
                case 3: base64 += "="; break;
            }

            var bytes = Convert.FromBase64String(base64);
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to decode base64url string");
            return string.Empty;
        }
    }

    private bool HasAttachments(JsonElement payload)
    {
        if (payload.TryGetProperty("parts", out var parts))
        {
            foreach (var part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("body", out var body) && body.TryGetProperty("attachmentId", out _))
                {
                    return true;
                }

                if (HasAttachments(part))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool IsSystemLabel(string labelId, bool ignoreInbox = false)
    {
        var systemLabels = new[]
        {
            "INBOX", "SENT", "DRAFT", "SPAM", "TRASH", "UNREAD", "STARRED", "IMPORTANT", "CHAT",
            "CATEGORY_PERSONAL", "CATEGORY_SOCIAL", "CATEGORY_PROMOTIONS", "CATEGORY_UPDATES", "CATEGORY_FORUMS",
        };

        return systemLabels.Contains(labelId.ToUpper());
    }

    private void ParseFromField(string fromFull, out string fromName, out string fromEmail, out string fromDomain)
    {
        fromName = string.Empty;
        fromEmail = string.Empty;
        fromDomain = string.Empty;

        if (string.IsNullOrEmpty(fromFull))
            return;

        var match = System.Text.RegularExpressions.Regex.Match(fromFull, @"(.+?)\s*<(.+?)>");
        if (match.Success)
        {
            fromName = match.Groups[1].Value.Trim().Trim('"');
            fromEmail = match.Groups[2].Value.Trim();
        }
        else
        {
            fromEmail = fromFull.Trim();
        }

        if (!string.IsNullOrEmpty(fromEmail) && fromEmail.Contains('@'))
        {
            fromDomain = fromEmail.Split('@')[1];
        }
    }

    private IEnumerable<string> ParseEmailAddresses(string emailString)
    {
        if (string.IsNullOrEmpty(emailString))
            return new List<string>();

        return emailString.Split(',', ';').Select(e => e.Trim()).Where(e => !string.IsNullOrEmpty(e))
            .Select(e => System.Text.RegularExpressions.Regex.Match(e, @"<(.+?)>").Success
                ? System.Text.RegularExpressions.Regex.Match(e, @"<(.+?)>").Groups[1].Value
                : e);
    }

    private async Task<Dictionary<string, string>> GetCachedLabelsAsync(CancellationToken cancellationToken, bool refresh = false)
    {
        var cachedLabels = refresh
            ? new Dictionary<string, string>()
            : await _folderCache.GetAllFoldersAsync(gmailSettings.TenantId, gmailSettings.AccountId, cancellationToken);

        if (cachedLabels.Count > 0)
        {
            _logger.LogDebug("Retrieved {Count} cached labels for {Username}", cachedLabels.Count, gmailSettings.Username);
            return new Dictionary<string, string>(cachedLabels, StringComparer.OrdinalIgnoreCase);
        }

        var url = $"{GmailApiBaseUrl}/users/me/labels";
        var content = await _api.ExecuteHttpAsync(
            provider: "google",
            operation: "Gmail.Labels.List",
            limiterGroup: "list",
            accountKey: gmailSettings.Username,
            maxConcurrency: 2,
            sendAsync: ct =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gmailSettings.AccessToken);
                return _httpClient.SendAsync(req, ct);
            },
            parseAsync: async (response, ct) =>
            {
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                return doc.RootElement.Clone();
            },
            ensureSuccess: true,
            cancellationToken: cancellationToken);

        var labelMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (content.TryGetProperty("labels", out var labels))
        {
            foreach (var label in labels.EnumerateArray())
            {
                if (label.TryGetProperty("name", out var name) && label.TryGetProperty("id", out var labelId))
                {
                    var nameStr = name.GetString();
                    var idStr = labelId.GetString();

                    if (!string.IsNullOrEmpty(nameStr) && !string.IsNullOrEmpty(idStr))
                    {
                        labelMap[nameStr] = idStr;
                        await _folderCache.SetFolderIdAsync(gmailSettings.TenantId, gmailSettings.AccountId, nameStr, idStr, cancellationToken);
                    }
                }
            }
        }

        _logger.LogDebug("Fetched and cached {Count} labels for {Username}", labelMap.Count, gmailSettings.Username);

        return labelMap;
    }

    private async Task<string> GetOrCreateLabelAsync(string labelName, CancellationToken cancellationToken)
    {
        if (labelName.ToLower() == "important")
            return "IMPORTANT";
        
        return await GetFolderIdAsync(labelName, cancellationToken) ?? await CreateFolderAsync(labelName, cancellationToken);
    }

    private async Task ModifyMessageLabelsAsync(string messageId, string[]? addLabels, string[]? removeLabels, CancellationToken cancellationToken)
    {
        try
        {
            var url = $"{GmailApiBaseUrl}/users/me/messages/{messageId}/modify";
            var modifyRequest = new Dictionary<string, object>();

            if (addLabels?.Length > 0)
            {
                modifyRequest["addLabelIds"] = addLabels;
            }

            if (removeLabels?.Length > 0)
            {
                modifyRequest["removeLabelIds"] = removeLabels;
            }

            await _api.ExecuteHttpAsync(
                provider: "google",
                operation: "Gmail.Messages.Modify",
                limiterGroup: "write",
                accountKey: gmailSettings.Username,
                maxConcurrency: 2,
                sendAsync: ct =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, url);
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gmailSettings.AccessToken);
                    req.Content = JsonContent.Create(modifyRequest);
                    return _httpClient.SendAsync(req, ct);
                },
                parseAsync: (_, _) => Task.FromResult(true),
                ensureSuccess: true,
                cancellationToken: cancellationToken);

            _logger.LogDebug("Successfully modified labels for message {MessageId} for {Username}", messageId, gmailSettings.Username);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to modify labels for message {MessageId} for {Username}", messageId, gmailSettings.Username);
            throw;
        }
    }
}
