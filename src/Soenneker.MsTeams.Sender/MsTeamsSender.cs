using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Soenneker.Dtos.MsTeams.Card;
using Soenneker.Extensions.Configuration;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Messages.MsTeams;
using Soenneker.MsTeams.Sender.Abstract;
using Soenneker.Utils.HttpClientCache.Abstract;
using Soenneker.Utils.Json;
using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.MsTeams.Sender;

public sealed class MsTeamsSender : IMsTeamsSender
{
    private readonly ILogger<MsTeamsSender> _logger;
    private readonly IConfiguration _configuration;
    private readonly IHttpClientCache _httpClientCache;

    private readonly ConcurrentDictionary<string, Uri> _webhookUrlByChannel = new(4, 7, StringComparer.Ordinal);

    public MsTeamsSender(IConfiguration configuration, ILogger<MsTeamsSender> logger, IHttpClientCache httpClientCache)
    {
        _configuration = configuration;
        _logger = logger;
        _httpClientCache = httpClientCache;
    }

    public Task<bool> SendMessage(MsTeamsMessage message, CancellationToken cancellationToken = default) =>
        SendCard(message.MsTeamsCard, message.Channel, cancellationToken);

    public async Task<bool> SendCard(MsTeamsCard card, string channel, CancellationToken cancellationToken = default)
    {
        if (!ReadFlag("MsTeams:Enabled"))
        {
            if (_logger.IsEnabled(LogLevel.Warning))
                _logger.LogWarning("MS Teams has been disabled, skipping message for channel {channel}", channel);
            return false;
        }

        Uri webhookUrl = _webhookUrlByChannel.GetOrAdd(channel, static (ch, config) => ResolveWebhookUrl(ch, config), _configuration);

        byte[] jsonContent = JsonUtil.SerializeToUtf8Bytes(card, MsTeamsJsonContext.Default.MsTeamsCard);

        using var request = new HttpRequestMessage(HttpMethod.Post, webhookUrl);
        request.Content = new ByteArrayContent(jsonContent);
        request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json; charset=utf-8");

        HttpClient client = await _httpClientCache.Get(nameof(MsTeamsSender), cancellationToken: cancellationToken)
                                                  .NoSync();

        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                                                         .NoSync();

        return IsSuccessfulSend(response);
    }

    private bool IsSuccessfulSend(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
            return true;

        if (response.StatusCode == (HttpStatusCode)429)
        {
            _logger.LogWarning("MS Teams rejected the notification because the webhook is rate limited (429)");
            return false;
        }

        if (_logger.IsEnabled(LogLevel.Error))
            _logger.LogError("MS Teams notification failed with status code {StatusCode}", response.StatusCode);
        return false;
    }

    private static Uri ResolveWebhookUrl(string channel, IConfiguration configuration)
    {
        if (channel.Contains(':', StringComparison.Ordinal))
            throw new InvalidOperationException("MS Teams channel names cannot contain configuration path separators.");

        var value = configuration.GetStringStrict($"MsTeams:{channel}:WebhookUrl");

        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException($"The MS Teams webhook configured for channel '{channel}' must be an absolute HTTPS URL.");

        return uri;
    }

    private bool ReadFlag(string key)
    {
        string? value = _configuration[key];
        if (value is null)
            return false;

        // Preserve the configuration binder's diagnostics for malformed values.
        return bool.TryParse(value, out bool flag) ? flag : _configuration.GetValue<bool>(key);
    }
}
