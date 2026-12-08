using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

using Alexander.Shared;

namespace Alexander.Services.AI;

//
// AI - START
#region AI

public sealed class AiClient(
	IAiClientStore clientStore,
	IEnumerable<IAiProvider> providers,
	AiPricing pricing,
	IOutputWriter output,
	IAppLog log) : IAiClient {

	private readonly Dictionary<string, IAiProvider> providersByName =
		providers.ToDictionary(
			provider => provider.Name,
			StringComparer.OrdinalIgnoreCase);

	public async Task<string> AskAsync(
		string? clientId,
		IReadOnlyList<ChatMessage> messages,
		CancellationToken cancellationToken) {

		var profile = await clientStore.ResolveAsync(clientId, cancellationToken);
		return (await SendAsync(profile, messages, printGuidance: true, cancellationToken)).Text;
	}

	// As AskAsync (the profile's own system prompt, the 429 guidance
	// printed), with the reply's token usage.
	public async Task<AiReply> AskWithUsageAsync(
		string? clientId,
		IReadOnlyList<ChatMessage> messages,
		CancellationToken cancellationToken) {

		var profile = await clientStore.ResolveAsync(clientId, cancellationToken);
		return await SendAsync(profile, messages, printGuidance: true, cancellationToken);
	}

	public async Task<AiReply> AskDetailedAsync(
		string? clientId,
		string systemPrompt,
		IReadOnlyList<ChatMessage> messages,
		CancellationToken cancellationToken) {

		var profile = (await clientStore.ResolveAsync(clientId, cancellationToken)).WithSystemPrompt(systemPrompt);
		return await SendAsync(profile, messages, printGuidance: false, cancellationToken);
	}

	// Every AI request goes through here. Limits are checked first, and a
	// request that would break one isn't sent: today's spending against
	// the daily cap (ai-prices.json), and the provider's own request and
	// token limits as its last response reported them. A refused request
	// is not retried: the caller stops, and AiRequestException.Failure
	// says why (rate limited, overloaded, out of credit). What a request
	// cost is added to today's spend - a refused one too (the provider
	// bills it), which is also logged with its request ID.
	private async Task<AiReply> SendAsync(
		AiClientProfile profile,
		IReadOnlyList<ChatMessage> messages,
		bool printGuidance,
		CancellationToken cancellationToken) {

		var provider = ResolveProvider(profile);

		AiHttp.ValidateProfile(profile);
		await pricing.EnforceDailyCapAsync(cancellationToken);
		AiRateLimits.EnsureAvailable(profile);

		try {
			var reply = await provider.SendAsync(profile, messages, cancellationToken);
			await pricing.RecordAsync(reply.Model, reply.InputTokens, reply.OutputTokens, cancellationToken);
			return reply;
		}
		catch (AiRefusalException refusal) {
			log.WriteLine(refusal.Describe());

			// Not cancellable: it's been billed, so it's counted either way.
			await pricing.RecordAsync(refusal.Usage.Model, refusal.Usage.InputTokens, refusal.Usage.OutputTokens, CancellationToken.None);
			throw;
		}
		catch (AiEmptyReplyException empty) {
			// No answer, but billed all the same (thinking tokens): counted and logged.
			log.WriteLine(empty.Describe());
			await pricing.RecordAsync(empty.Usage.Model, empty.Usage.InputTokens, empty.Usage.OutputTokens, CancellationToken.None);
			throw;
		}
		catch (AiRequestException exception) {
			// The 429 guidance is about going too fast - wrong for a
			// used-up quota, whose message already says what to do.
			if (printGuidance && exception.Failure != AiFailure.OutOfCredit) {
				await ProviderGuidanceWriter.PrintIfAvailableAsync(
					output, provider, profile, exception.StatusCode);
			}

			throw;
		}
	}

	public async Task<IReadOnlyList<string>> ListModelsAsync(
		AiClientProfile profile,
		CancellationToken cancellationToken) {

		var provider = ResolveProvider(profile);

		AiHttp.ValidateProfile(profile);

		try {
			return await provider.ListModelsAsync(profile, cancellationToken);
		}
		catch (AiRequestException exception) {
			await ProviderGuidanceWriter.PrintIfAvailableAsync(
				output, provider, profile, exception.StatusCode);
			throw;
		}
	}

	// Whether this client's provider can run tool rounds (file tools).
	public async Task<bool> SupportsToolsAsync(string? clientId, CancellationToken cancellationToken) {
		var profile = await clientStore.ResolveAsync(clientId, cancellationToken);
		return providersByName.TryGetValue(profile.Provider, out var provider) && provider is IAiToolProvider;
	}

	// One round of a tool-using conversation, under the same rules as any
	// request: limits first, never retried, billed tokens (cache writes and
	// reads weighed in) added to the spend, a refusal logged and counted.
	public async Task<AiToolRound> SendToolRoundAsync(
		string? clientId,
		string systemPrompt,
		System.Text.Json.Nodes.JsonArray messages,
		System.Text.Json.Nodes.JsonArray tools,
		bool noMoreTools,
		CancellationToken cancellationToken) {

		var profile = (await clientStore.ResolveAsync(clientId, cancellationToken)).WithSystemPrompt(systemPrompt);

		if (ResolveProvider(profile) is not IAiToolProvider provider) {
			throw new InvalidOperationException($"{profile.Provider} clients can't use file tools.");
		}

		AiHttp.ValidateProfile(profile);
		await pricing.EnforceDailyCapAsync(cancellationToken);
		AiRateLimits.EnsureAvailable(profile);

		try {
			var round = await provider.SendToolRoundAsync(profile, messages, tools, noMoreTools, cancellationToken);
			await pricing.RecordAsync(round.Usage.Model, round.EffectiveInputTokens, round.Usage.OutputTokens, cancellationToken);
			return round;
		}
		catch (AiRefusalException refusal) {
			log.WriteLine(refusal.Describe());
			await pricing.RecordAsync(refusal.Usage.Model, refusal.Usage.InputTokens, refusal.Usage.OutputTokens, CancellationToken.None);
			throw;
		}
	}

	private IAiProvider ResolveProvider(AiClientProfile profile) {
		if (!providersByName.TryGetValue(profile.Provider, out var provider)) {
			throw new InvalidOperationException(
				$"Unsupported provider '{profile.Provider}'. " +
				$"Registered providers: {string.Join(", ", providersByName.Keys)}.");
		}

		return provider;
	}
}

public sealed class AiClientProfile {
	public string Id { get; set; } = "";
	public string Provider { get; set; } = "openai";
	public string BaseUrl { get; set; } = "https://api.openai.com";
	// The key, in memory. clients.json holds it encrypted instead
	// (ApiKeyProtected); a plain one found there is from before that, and
	// is encrypted the next time the file is read.
	public string? ApiKey { get; set; }

	// The saved key, encrypted for this Windows account (KeyProtection).
	public string? ApiKeyProtected { get; set; }

	public string? ApiKeyEnvironmentVariable { get; set; }

	// A saved key this account can't decrypt (the file came from another
	// account or PC): it has to be set again.
	[System.Text.Json.Serialization.JsonIgnore]
	public bool KeyUnreadable { get; set; }
	public string Model { get; set; } = "gpt-4.1-mini";
	public string? OrganizationId { get; set; }
	public string? ProjectId { get; set; }

	public string SystemPrompt { get; set; } =
		"You are a concise, helpful assistant, callable from the command " +
		"line of a folder-automation tool. When given file content, focus " +
		"your answer on it.";

	// The same client for one request with another system prompt (a
	// task's template); the saved profile is untouched.
	public AiClientProfile WithSystemPrompt(string systemPrompt) {
		var copy = Copy();
		copy.SystemPrompt = systemPrompt;
		return copy;
	}

	public AiClientProfile Copy() {
		return (AiClientProfile)MemberwiseClone();
	}
}

// A provider's answer: its text, the tokens it billed when it says (null
// when it doesn't), and which client and model answered.
public sealed record AiReply(string Text, int? InputTokens, int? OutputTokens, string ProfileId, string Provider, string Model);

public interface IAiClient {
	// clientId null means "use the configured default" (AppState.DefaultAiClientId).
	Task<string> AskAsync(
		string? clientId,
		IReadOnlyList<ChatMessage> messages,
		CancellationToken cancellationToken);

	// AskAsync with the reply's token usage (for printing what it cost).
	Task<AiReply> AskWithUsageAsync(
		string? clientId,
		IReadOnlyList<ChatMessage> messages,
		CancellationToken cancellationToken);

	// systemPrompt replaces the profile's own for this request; the reply
	// carries token usage, for showing what a request cost. Nothing is
	// printed on failure: the caller shows the exception's reason.
	Task<AiReply> AskDetailedAsync(
		string? clientId,
		string systemPrompt,
		IReadOnlyList<ChatMessage> messages,
		CancellationToken cancellationToken);

	// profile is passed directly (not a clientId) so the caller can query
	// a provider ad hoc, before ever saving a client profile for it.
	Task<IReadOnlyList<string>> ListModelsAsync(
		AiClientProfile profile,
		CancellationToken cancellationToken);

	// Tool use (file tools for AI steps): whether the client can, and one
	// round. Defaults for clients that can't (test fakes, older code).
	Task<bool> SupportsToolsAsync(string? clientId, CancellationToken cancellationToken) {
		return Task.FromResult(false);
	}

	Task<AiToolRound> SendToolRoundAsync(
		string? clientId,
		string systemPrompt,
		System.Text.Json.Nodes.JsonArray messages,
		System.Text.Json.Nodes.JsonArray tools,
		bool noMoreTools,
		CancellationToken cancellationToken) {

		throw new InvalidOperationException("This AI client can't use file tools.");
	}
}

public interface IAiProvider {
	string Name { get; }

	// Auto-fills a sensible host when a profile's --provider changes.
	// Owned by the provider itself, not the profile data model, so
	// adding a provider is a single self-contained addition.
	string DefaultBaseUrl { get; }

	Task<AiReply> SendAsync(
		AiClientProfile profile,
		IReadOnlyList<ChatMessage> messages,
		CancellationToken cancellationToken);

	Task<IReadOnlyList<string>> ListModelsAsync(
		AiClientProfile profile,
		CancellationToken cancellationToken);

	// Returns step-by-step guidance for a failed HTTP status this provider
	// has something specific to say about (401, 429, a 5xx outage, ...),
	// or null for anything it has no special advice for.
	StatusGuidance? DescribeStatus(HttpStatusCode statusCode);
}

// One status code's worth of guidance. ApiKeyFlagExample is null for
// non-credential problems (a 429 or 500 isn't fixed by rotating a key),
// in which case the writer skips the "/ai set" step entirely.
public sealed record StatusGuidance(
	string Explanation,
	string FirstStep,
	string? ApiKeyFlagExample);

public sealed record AiClientProfileFile(
	IReadOnlyList<AiClientProfile> Clients);

public interface IAiClientStore {
	IReadOnlyList<string> ProviderNames { get; }
	bool SupportsProvider(string name);
	string DefaultBaseUrl(string provider);

	Task<IReadOnlyList<AiClientProfile>> LoadAllAsync(
		CancellationToken cancellationToken);

	Task<AiClientProfile?> LoadAsync(
		string id,
		CancellationToken cancellationToken);

	// id null resolves AppState.DefaultAiClientId instead; throws a clear
	// message if neither is set, pointing at /ai set and /ai use.
	Task<AiClientProfile> ResolveAsync(
		string? id,
		CancellationToken cancellationToken);

	Task SaveAsync(AiClientProfile profile, CancellationToken cancellationToken);
}

public sealed class AiClientStore(
	AppPaths paths,
	IStateStore stateStore,
	IEnumerable<IAiProvider> providers) : IAiClientStore {

	private readonly Dictionary<string, IAiProvider> providersByName =
		providers.ToDictionary(
			provider => provider.Name,
			StringComparer.OrdinalIgnoreCase);

	public IReadOnlyList<string> ProviderNames { get; } =
		providers.Select(provider => provider.Name).ToArray();

	public bool SupportsProvider(string name) {
		return ProviderNames.Contains(name, StringComparer.OrdinalIgnoreCase);
	}

	public string DefaultBaseUrl(string provider) {
		return providersByName.TryGetValue(provider, out var match)
			? match.DefaultBaseUrl
			: "https://api.openai.com";
	}

	// Keys come back decrypted (in memory only). A plain key still in the
	// file (saved before encryption) is encrypted there now.
	public async Task<IReadOnlyList<AiClientProfile>> LoadAllAsync(
		CancellationToken cancellationToken) {

		var file = await JsonFiles.ReadAsync<AiClientProfileFile>(
			paths.ClientsFile,
			cancellationToken);

		var clients = file?.Clients ?? Array.Empty<AiClientProfile>();
		var plainOnDisk = false;

		foreach (var client in clients) {
			if (KeyProtection.IsProtected(client.ApiKeyProtected)) {
				try {
					client.ApiKey = KeyProtection.Unprotect(client.ApiKeyProtected!);
				}
				catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or FormatException or PlatformNotSupportedException) {
					client.ApiKey = null;
					client.KeyUnreadable = true;
				}
			} else if (!string.IsNullOrWhiteSpace(client.ApiKey)) {
				plainOnDisk = true;
			}
		}

		if (plainOnDisk && KeyProtection.IsAvailable) {
			await WriteAsync(clients, cancellationToken);
		}

		return clients;
	}

	// Never writes a key in plain text where it can encrypt it; a key it
	// couldn't decrypt is kept as it was, for the account that can.
	private async Task WriteAsync(
		IReadOnlyList<AiClientProfile> clients,
		CancellationToken cancellationToken) {

		var stored = clients.Select(client => {
			var copy = client.Copy();

			if (client.KeyUnreadable) {
				copy.ApiKey = null;
			} else if (!string.IsNullOrWhiteSpace(client.ApiKey) && KeyProtection.IsAvailable) {
				copy.ApiKeyProtected = KeyProtection.Protect(client.ApiKey);
				copy.ApiKey = null;
			} else if (string.IsNullOrWhiteSpace(client.ApiKey)) {
				copy.ApiKey = null;
				copy.ApiKeyProtected = null;
			}

			return copy;
		}).ToList();

		await JsonFiles.WriteAsync(
			paths.ClientsFile,
			new AiClientProfileFile(stored),
			cancellationToken);
	}

	public async Task<AiClientProfile?> LoadAsync(
		string id,
		CancellationToken cancellationToken) {

		var clients = await LoadAllAsync(cancellationToken);

		return clients.FirstOrDefault(client =>
			string.Equals(client.Id, id, StringComparison.OrdinalIgnoreCase));
	}

	public async Task<AiClientProfile> ResolveAsync(
		string? id,
		CancellationToken cancellationToken) {

		var resolvedId = id;

		if (string.IsNullOrWhiteSpace(resolvedId)) {
			var state = await stateStore.LoadAsync(cancellationToken);
			resolvedId = state.DefaultAiClientId;
		}

		if (string.IsNullOrWhiteSpace(resolvedId)) {
			throw new InvalidOperationException(
				"No AI client is configured. Use /ai set to create one, " +
				"then /ai use to make it the default (or pass --id explicitly).");
		}

		return await LoadAsync(resolvedId, cancellationToken)
			?? throw new InvalidOperationException(
				$"AI client '{resolvedId}' not found. Use /ai list.");
	}

	public async Task SaveAsync(
		AiClientProfile profile,
		CancellationToken cancellationToken) {

		var clients = (await LoadAllAsync(cancellationToken)).ToList();

		var index = clients.FindIndex(client =>
			string.Equals(client.Id, profile.Id, StringComparison.OrdinalIgnoreCase));

		if (index >= 0) {
			clients[index] = profile;
		} else {
			clients.Add(profile);
		}

		// A new key (or none) replaces one that couldn't be read.
		if (profile.ApiKey is not null || profile.ApiKeyEnvironmentVariable is not null) {
			profile.KeyUnreadable = false;
		}

		await WriteAsync(clients, cancellationToken);
	}
}

// Shared by every provider's DescribeStatus: check the specific codes it
// has something to say about, then fall back to a generic "this is a
// server-side outage" guidance for any other 5xx.
internal static class StatusGuidanceLookup {
	public static StatusGuidance? Resolve(
		IReadOnlyDictionary<HttpStatusCode, StatusGuidance> specific,
		StatusGuidance? serverErrorFallback,
		HttpStatusCode statusCode) {

		if (specific.TryGetValue(statusCode, out var guidance)) {
			return guidance;
		}

		return (int)statusCode >= 500 ? serverErrorFallback : null;
	}
}

public sealed class OpenAiResponsesProvider(
	IHttpClientFactory httpClientFactory) : IAiProvider {

	public string Name => "openai";
	public string DefaultBaseUrl => "https://api.openai.com";

	private static readonly IReadOnlyDictionary<HttpStatusCode, StatusGuidance> Guidance =
		new Dictionary<HttpStatusCode, StatusGuidance> {
			[HttpStatusCode.Unauthorized] = new StatusGuidance(
				"OpenAI rejected the request with HTTP 401: the API key is " +
					"missing, invalid, or has been revoked.",
				"Get a current key: https://platform.openai.com/api-keys",
				"--api-key=sk-... (or --api-key-env=OPENAI_API_KEY)"),
			[HttpStatusCode.TooManyRequests] = new StatusGuidance(
				"OpenAI rejected the request with HTTP 429: you're sending " +
					"requests faster than your current rate limit or quota allows.",
				"Wait a few seconds and retry, or check your limits: " +
					"https://platform.openai.com/account/limits",
				null)
		};

	private static readonly StatusGuidance ServerErrorGuidance = new(
		"OpenAI returned a server error - this is on their end, not your " +
			"configuration.",
		"Check https://status.openai.com, then try again shortly.",
		null);

	public StatusGuidance? DescribeStatus(HttpStatusCode statusCode) {
		return StatusGuidanceLookup.Resolve(Guidance, ServerErrorGuidance, statusCode);
	}

	public async Task<AiReply> SendAsync(
		AiClientProfile profile,
		IReadOnlyList<ChatMessage> messages,
		CancellationToken cancellationToken) {

		var history = AiHttp.BuildMessages(profile, messages);

		var payload = new {
			model = profile.Model,
			input = history.Select(message => new {
				role = message.Role,
				content = message.Content
			}).ToArray()
		};

		using var document = await AiHttp.PostAsync(
			httpClientFactory,
			profile,
			"responses",
			payload,
			cancellationToken);

		var root = document.RootElement;

		if (root.TryGetProperty("status", out var status)
			&& status.GetString() is "failed" or "cancelled" or "incomplete") {

			throw new InvalidOperationException(
				$"Provider returned response status '{status.GetString()}'.");
		}

		if (root.TryGetProperty("output_text", out var directText)
			&& directText.ValueKind == JsonValueKind.String
			&& !string.IsNullOrWhiteSpace(directText.GetString())) {

			return AiHttp.Reply(profile, directText.GetString()!.Trim(), root, "input_tokens", "output_tokens");
		}

		var parts = new List<string>();

		if (root.TryGetProperty("output", out var output)
			&& output.ValueKind == JsonValueKind.Array) {

			foreach (var item in output.EnumerateArray()) {
				if (!item.TryGetProperty("content", out var contentArray)
					|| contentArray.ValueKind != JsonValueKind.Array) {

					continue;
				}

				foreach (var contentItem in contentArray.EnumerateArray()) {
					if (contentItem.TryGetProperty("text", out var text)
						&& text.ValueKind == JsonValueKind.String) {

						parts.Add(text.GetString() ?? "");
					}
				}
			}
		}

		if (parts.Count == 0) {
			throw new InvalidOperationException(
				"The provider returned no text response.");
		}

		return AiHttp.Reply(profile, string.Join(Environment.NewLine, parts).Trim(), root, "input_tokens", "output_tokens");
	}

	public async Task<IReadOnlyList<string>> ListModelsAsync(
		AiClientProfile profile,
		CancellationToken cancellationToken) {

		using var document = await AiHttp.GetAsync(
			httpClientFactory,
			profile,
			"models",
			cancellationToken);

		return AiHttp.ParseModelIds(document);
	}
}

// Talks to Anthropic's native Messages API (api.anthropic.com/v1/messages).
public sealed class ClaudeProvider(
	IHttpClientFactory httpClientFactory) : IAiProvider, IAiToolProvider {

	// The Messages API requires max_tokens; there is no server-side default.
	// Current models (Opus 5.5...) always think first, and the thinking
	// counts toward this: too low, and a hard question uses it all up
	// thinking, with no answer written (stop_reason max_tokens). 16,000 is
	// the recommended ceiling for a request that isn't streamed. It's a
	// ceiling, not a charge: only what's written is billed.
	public const int MaxTokens = 16000;
	private const string ApiVersion = "2023-06-01";

	public string Name => "claude";
	public string DefaultBaseUrl => "https://api.anthropic.com";

	private static readonly IReadOnlyDictionary<HttpStatusCode, StatusGuidance> Guidance =
		new Dictionary<HttpStatusCode, StatusGuidance> {
			[HttpStatusCode.Unauthorized] = new StatusGuidance(
				"Anthropic rejected the request with HTTP 401: the x-api-key " +
					"header is missing, invalid, or has been revoked.",
				"Get a current key: https://console.anthropic.com/settings/keys",
				"--api-key=sk-ant-... (or --api-key-env=ANTHROPIC_API_KEY)"),
			[HttpStatusCode.TooManyRequests] = new StatusGuidance(
				"Anthropic rejected the request with HTTP 429: you're sending " +
					"requests faster than your current rate limit allows.",
				"Wait a few seconds and retry, or check your limits: " +
					"https://console.anthropic.com/settings/limits",
				null)
		};

	private static readonly StatusGuidance ServerErrorGuidance = new(
		"Anthropic returned a server error - this is on their end, not " +
			"your configuration.",
		"Check https://status.anthropic.com, then try again shortly.",
		null);

	public StatusGuidance? DescribeStatus(HttpStatusCode statusCode) {
		return StatusGuidanceLookup.Resolve(Guidance, ServerErrorGuidance, statusCode);
	}

	// One tool round (IAiToolProvider). The conversation is cached
	// (top-level cache_control), so each round re-reads earlier ones at a
	// tenth of the price. The reply's content goes back unchanged -
	// thinking blocks must be passed back as they came.
	public async Task<AiToolRound> SendToolRoundAsync(
		AiClientProfile profile,
		System.Text.Json.Nodes.JsonArray messages,
		System.Text.Json.Nodes.JsonArray tools,
		bool noMoreTools,
		CancellationToken cancellationToken) {

		var payload = new System.Text.Json.Nodes.JsonObject {
			["model"] = profile.Model,
			["max_tokens"] = MaxTokens,
			["messages"] = messages.DeepClone(),
			["tools"] = tools.DeepClone(),
			["cache_control"] = new System.Text.Json.Nodes.JsonObject { ["type"] = "ephemeral" }
		};

		if (!string.IsNullOrWhiteSpace(profile.SystemPrompt)) {
			payload["system"] = profile.SystemPrompt;
		}

		if (noMoreTools) {
			payload["tool_choice"] = new System.Text.Json.Nodes.JsonObject { ["type"] = "none" };
		}

		string? requestId = null;

		using var document = await AiHttp.PostAsync(
			httpClientFactory,
			profile,
			"messages",
			payload,
			cancellationToken,
			request => request.Headers.Add("anthropic-version", ApiVersion),
			response => requestId = AiHttp.RequestId(response));

		var root = document.RootElement;
		var stopReason = root.TryGetProperty("stop_reason", out var reason) && reason.ValueKind == JsonValueKind.String ? reason.GetString() : null;
		var content = root.TryGetProperty("content", out var blocks) && blocks.ValueKind == JsonValueKind.Array
			? (System.Text.Json.Nodes.JsonNode.Parse(blocks.GetRawText()) as System.Text.Json.Nodes.JsonArray ?? [])
			: [];

		var text = string.Join(Environment.NewLine, content
			.OfType<System.Text.Json.Nodes.JsonObject>()
			.Where(block => (string?)block["type"] == "text")
			.Select(block => (string?)block["text"] ?? "")).Trim();

		var usage = AiHttp.Reply(profile, text, root, "input_tokens", "output_tokens");

		if (stopReason == "refusal") {
			var usual = new HashSet<string>(StringComparer.Ordinal) { "id", "type", "role", "model", "content", "stop_reason", "stop_sequence", "usage", "container" };
			var extra = string.Join(", ", root.EnumerateObject()
				.Where(property => !usual.Contains(property.Name) && property.Value.ValueKind != JsonValueKind.Null)
				.Select(property => $"{property.Name}: {property.Value.GetRawText()}"));

			throw new AiRefusalException(usage, requestId, root.TryGetProperty("id", out var id) ? id.GetString() : null, stopReason, extra.Length == 0 ? null : extra, text);
		}

		int Count(string name) {
			return root.TryGetProperty("usage", out var counts) && counts.ValueKind == JsonValueKind.Object
				&& counts.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : 0;
		}

		return new AiToolRound(content, stopReason, usage, Count("cache_read_input_tokens"), Count("cache_creation_input_tokens"));
	}

	public async Task<AiReply> SendAsync(
		AiClientProfile profile,
		IReadOnlyList<ChatMessage> messages,
		CancellationToken cancellationToken) {

		var history = messages
			.Where(message => message.Role != "system")
			.Select(message => {
				var role = message.Role.ToLowerInvariant();

				if (role is not ("user" or "assistant")) {
					throw new InvalidOperationException(
						"An unsupported message role was passed to the provider.");
				}

				return new {
					role,
					content = message.Content
				};
			})
			.ToArray();

		var payload = new {
			model = profile.Model,
			max_tokens = MaxTokens,
			system = string.IsNullOrWhiteSpace(profile.SystemPrompt)
				? null
				: profile.SystemPrompt,
			messages = history
		};

		string? requestId = null;

		using var document = await AiHttp.PostAsync(
			httpClientFactory,
			profile,
			"messages",
			payload,
			cancellationToken,
			request => {
				request.Headers.Add("anthropic-version", ApiVersion);
			},
			response => requestId = AiHttp.RequestId(response));

		var root = document.RootElement;
		var parts = new List<string>();

		if (root.TryGetProperty("content", out var content)
			&& content.ValueKind == JsonValueKind.Array) {

			foreach (var item in content.EnumerateArray()) {
				if (item.TryGetProperty("type", out var type)
					&& type.GetString() == "text"
					&& item.TryGetProperty("text", out var text)
					&& text.ValueKind == JsonValueKind.String) {

					parts.Add(text.GetString() ?? "");
				}
			}
		}

		var answer = string.Join(Environment.NewLine, parts).Trim();

		// Declined: billed all the same, so the usage goes with it; and
		// whatever else the reply says about why (any fields beyond the
		// usual ones), for the log.
		if (root.TryGetProperty("stop_reason", out var stopReason)
			&& stopReason.ValueKind == JsonValueKind.String
			&& stopReason.GetString() == "refusal") {

			var usual = new HashSet<string>(StringComparer.Ordinal) {
				"id", "type", "role", "model", "content", "stop_reason", "stop_sequence", "usage", "container"
			};

			var extra = string.Join(", ", root.EnumerateObject()
				.Where(property => !usual.Contains(property.Name) && property.Value.ValueKind != JsonValueKind.Null)
				.Select(property => {
					var raw = property.Value.GetRawText();
					return $"{property.Name}: {(raw.Length <= 2000 ? raw : raw[..2000] + " …")}";
				}));

			throw new AiRefusalException(
				AiHttp.Reply(profile, answer, root, "input_tokens", "output_tokens"),
				requestId,
				root.TryGetProperty("id", out var id) ? id.GetString() : null,
				stopReason.GetString(),
				extra.Length == 0 ? null : extra,
				answer);
		}

		// No text at all - typically the whole allowance went on thinking
		// (stop_reason max_tokens). Billed, so counted and logged, and the
		// message says which it was.
		if (parts.Count == 0 || answer.Length == 0) {
			var blocks = content.ValueKind == JsonValueKind.Array
				? string.Join(", ", content.EnumerateArray()
					.Select(item => item.TryGetProperty("type", out var type) ? type.GetString() ?? "?" : "?"))
				: "";

			throw new AiEmptyReplyException(
				AiHttp.Reply(profile, "", root, "input_tokens", "output_tokens"),
				requestId,
				root.TryGetProperty("id", out var id) ? id.GetString() : null,
				root.TryGetProperty("stop_reason", out var reason) && reason.ValueKind == JsonValueKind.String ? reason.GetString() : null,
				blocks.Length == 0 ? "nothing" : blocks,
				MaxTokens);
		}

		return AiHttp.Reply(profile, answer, root, "input_tokens", "output_tokens");
	}

	public async Task<IReadOnlyList<string>> ListModelsAsync(
		AiClientProfile profile,
		CancellationToken cancellationToken) {

		using var document = await AiHttp.GetAsync(
			httpClientFactory,
			profile,
			"models",
			cancellationToken,
			request => {
				request.Headers.Add("anthropic-version", ApiVersion);
			});

		return AiHttp.ParseModelIds(document);
	}
}

// Supports services implementing the OpenAI Chat Completions protocol.
// Native provider APIs can be added as separate IAiProvider implementations.
public sealed class OpenAiCompatibleProvider(
	IHttpClientFactory httpClientFactory) : IAiProvider {

	public string Name => "openai-compatible";
	public string DefaultBaseUrl => "https://api.openai.com";

	private static readonly IReadOnlyDictionary<HttpStatusCode, StatusGuidance> Guidance =
		new Dictionary<HttpStatusCode, StatusGuidance> {
			[HttpStatusCode.Unauthorized] = new StatusGuidance(
				"The endpoint rejected the request with HTTP 401: the key " +
					"it expects is missing, invalid, or in a format it " +
					"doesn't recognize. Since this is a custom endpoint, " +
					"there's no single dashboard to point at.",
				"Check that endpoint's own docs for the key it expects " +
					"(some self-hosted servers need no key at all).",
				"--api-key=... (or --api-key-env=SOME_ENV_VAR)"),
			[HttpStatusCode.TooManyRequests] = new StatusGuidance(
				"The endpoint rejected the request with HTTP 429: you're " +
					"sending requests faster than it allows.",
				"Wait a few seconds and retry, or check that endpoint's " +
					"own rate-limit docs.",
				null)
		};

	private static readonly StatusGuidance ServerErrorGuidance = new(
		"The endpoint returned a server error - check whether it's up " +
			"and reachable.",
		"Check that endpoint's status page or logs, then try again shortly.",
		null);

	public StatusGuidance? DescribeStatus(HttpStatusCode statusCode) {
		return StatusGuidanceLookup.Resolve(Guidance, ServerErrorGuidance, statusCode);
	}

	public async Task<AiReply> SendAsync(
		AiClientProfile profile,
		IReadOnlyList<ChatMessage> messages,
		CancellationToken cancellationToken) {

		var history = AiHttp.BuildMessages(profile, messages);

		var payload = new {
			model = profile.Model,
			messages = history.Select(message => new {
				role = message.Role,
				content = message.Content
			}).ToArray()
		};

		using var document = await AiHttp.PostAsync(
			httpClientFactory,
			profile,
			"chat/completions",
			payload,
			cancellationToken);

		var root = document.RootElement;

		if (root.TryGetProperty("choices", out var choices)
			&& choices.ValueKind == JsonValueKind.Array) {

			foreach (var choice in choices.EnumerateArray()) {
				if (choice.TryGetProperty("message", out var message)
					&& message.TryGetProperty("content", out var content)
					&& content.ValueKind == JsonValueKind.String
					&& !string.IsNullOrWhiteSpace(content.GetString())) {

					return AiHttp.Reply(profile, content.GetString()!.Trim(), root, "prompt_tokens", "completion_tokens");
				}
			}
		}

		throw new InvalidOperationException(
			"The provider returned no text response.");
	}

	public async Task<IReadOnlyList<string>> ListModelsAsync(
		AiClientProfile profile,
		CancellationToken cancellationToken) {

		using var document = await AiHttp.GetAsync(
			httpClientFactory,
			profile,
			"models",
			cancellationToken);

		return AiHttp.ParseModelIds(document);
	}
}

// The invariant "look up guidance, print it if there is any" skeleton
// AiClient calls for every failed request, regardless of status code.
public static class ProviderGuidanceWriter {
	public static Task PrintIfAvailableAsync(
		IOutputWriter output,
		IAiProvider provider,
		AiClientProfile profile,
		HttpStatusCode statusCode) {

		var guidance = provider.DescribeStatus(statusCode);

		if (guidance is null) {
			return Task.CompletedTask;
		}

		output.WriteLine(
			$"--- {(int)statusCode} {statusCode}: {profile.Id} ({provider.Name}) ---");
		output.WriteLine(guidance.Explanation);

		if (guidance.ApiKeyFlagExample is not null) {
			output.WriteLine(AiHttp.DescribeKeySource(profile));
		}

		output.WriteLine();
		output.WriteLine("To fix it:");
		output.WriteLine($"  1. {guidance.FirstStep}");

		if (guidance.ApiKeyFlagExample is not null) {
			output.WriteLine(
				$"  2. Update this profile: /ai set --id={profile.Id} " +
				guidance.ApiKeyFlagExample);
			output.WriteLine(
				$"  3. Verify it works: /ai models --id={profile.Id}");
		}

		output.WriteLine("---");
		output.WriteLine();

		return Task.CompletedTask;
	}
}

// Carries the HTTP status code so callers can branch on it (e.g. 401 ->
// run the provider's walkthrough) without parsing the message string.
public sealed class AiRequestException(
	HttpStatusCode statusCode,
	string message,
	AiFailure failure = AiFailure.Other,
	string? errorType = null,
	TimeSpan? retryAfter = null) : InvalidOperationException(message) {

	public HttpStatusCode StatusCode { get; } = statusCode;

	// What kind of refusal it was, so callers (and people) know whether
	// waiting helps.
	public AiFailure Failure { get; } = failure;

	// The provider's own error type, e.g. rate_limit_error or
	// insufficient_quota - only the type, never its message text.
	public string? ErrorType { get; } = errorType;

	// How long the provider asked to wait (its retry-after header).
	public TimeSpan? RetryAfter { get; } = retryAfter;
}

public enum AiFailure {
	Other,

	// Too many requests for now; waiting helps.
	RateLimited,

	// The provider is busy; trying again shortly helps.
	Overloaded,

	// Out of credit, over the plan, or over a spending limit; waiting
	// doesn't help - the account needs topping up or the limit raising.
	OutOfCredit
}

// Alexander's own limits (ai-prices.json) refused the request before it
// was sent.
public sealed class AiLimitException(string message) : InvalidOperationException(message);

// The provider answered but declined to (Anthropic's stop_reason
// "refusal"). It still bills the tokens, so Usage comes along for the spend
// to count; the rest goes to logs.txt, to look into why. Still an
// InvalidOperationException, so callers that show why an AI step stopped
// carry on as before.
public sealed class AiRefusalException(
	AiReply usage,
	string? requestId,
	string? messageId,
	string? stopReason,
	string? extraFields,
	string? partialText)
	: InvalidOperationException(
		"The provider refused this request." +
		(requestId is null ? "" : $" Request ID {requestId}.") +
		$" Details are in {LogFile}") {

	// Where FileAppLog writes (AppPaths.LogsFile); the full path, so the
	// GUI can show it as a link.
	public static string LogFile => Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "state", "logs.txt");

	public AiReply Usage { get; } = usage;
	public string? RequestId { get; } = requestId;

	// For logs.txt, one entry. Partial text: what it had written before it
	// stopped, if anything (cut short).
	public string Describe() {
		const int MaxPartial = 500;

		var lines = new List<string> {
			$"AI refusal: {Usage.Provider} {Usage.Model} (client {Usage.ProfileId}), stop_reason {stopReason ?? "?"}",
			$"  request ID: {RequestId ?? "(none sent)"}, message ID: {messageId ?? "(none)"}",
			$"  tokens: {Usage.InputTokens?.ToString() ?? "?"} in, {Usage.OutputTokens?.ToString() ?? "?"} out (counted in the spend)"
		};

		if (!string.IsNullOrWhiteSpace(extraFields)) {
			lines.Add($"  other fields in the reply: {extraFields}");
		}

		lines.Add(string.IsNullOrWhiteSpace(partialText)
			? "  partial text: (none)"
			: $"  partial text ({partialText.Length:N0} chars): {(partialText.Length <= MaxPartial ? partialText : partialText[..MaxPartial] + " …").ReplaceLineEndings(" / ")}");

		return string.Join(Environment.NewLine, lines);
	}
}

// The provider answered with no text - Anthropic's reply held only a
// thinking block, or nothing. Usually stop_reason "max_tokens": it spent
// the whole allowance thinking before writing anything. Billed like any
// reply, so Usage comes along for the spend; the details go to logs.txt.
public sealed class AiEmptyReplyException(
	AiReply usage,
	string? requestId,
	string? messageId,
	string? stopReason,
	string blocks,
	int maxTokens)
	: InvalidOperationException(Explain(usage, requestId, stopReason, maxTokens)) {

	public AiReply Usage { get; } = usage;

	private static string Explain(AiReply usage, string? requestId, string? stopReason, int maxTokens) {
		var billed = usage.OutputTokens is { } output ? $" It was billed for {output:N0} output tokens." : "";
		var id = requestId is null ? "" : $" Request ID {requestId}.";

		return stopReason == "max_tokens"
			? $"The AI used its whole {maxTokens:N0}-token allowance thinking and was cut off before it wrote an answer.{billed} " +
				$"Ask for less in one step (split it into smaller ones), or try again.{id}"
			: $"The provider returned no text (stop reason: {stopReason ?? "none given"}).{billed}{id} Details are in {AiRefusalException.LogFile}";
	}

	public string Describe() {
		return string.Join(Environment.NewLine,
			$"AI empty reply: {Usage.Provider} {Usage.Model} (client {Usage.ProfileId}), stop_reason {stopReason ?? "?"}, max_tokens {maxTokens}",
			$"  request ID: {requestId ?? "(none sent)"}, message ID: {messageId ?? "(none)"}",
			$"  tokens: {Usage.InputTokens?.ToString() ?? "?"} in, {Usage.OutputTokens?.ToString() ?? "?"} out (counted in the spend)",
			$"  content blocks: {blocks}");
	}
}

public static class AiHttp {
	// The reply plus the provider's usage block, when it sent one: each
	// API names the two counts its own way (usage.input_tokens/output_tokens
	// for Anthropic and OpenAI Responses, prompt_tokens/completion_tokens
	// for Chat Completions).
	public static AiReply Reply(AiClientProfile profile, string text, JsonElement root, string inputName, string outputName) {
		int? Count(string name) {
			return root.TryGetProperty("usage", out var usage)
				&& usage.ValueKind == JsonValueKind.Object
				&& usage.TryGetProperty(name, out var value)
				&& value.TryGetInt32(out var count)
					? count
					: null;
		}

		return new AiReply(text, Count(inputName), Count(outputName), profile.Id, profile.Provider, profile.Model);
	}

	public static void ValidateProfile(AiClientProfile profile) {
		if (string.IsNullOrWhiteSpace(profile.Model)) {
			throw new InvalidOperationException("A model is required.");
		}

		_ = Endpoint(profile.BaseUrl, "responses");
	}

	public static Uri Endpoint(string baseUrl, string resource) {
		if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
			|| (uri.Scheme != Uri.UriSchemeHttps
				&& uri.Scheme != Uri.UriSchemeHttp)
			|| !string.IsNullOrEmpty(uri.Query)
			|| !string.IsNullOrEmpty(uri.Fragment)
			|| !string.IsNullOrEmpty(uri.UserInfo)) {

			throw new InvalidOperationException(
				"Base URL must be an absolute HTTP(S) URL " +
				"without credentials, a query, or a fragment.");
		}

		var url = uri.AbsoluteUri.TrimEnd('/');

		// A host-only URL receives /v1. Explicit API paths such as /v1
		// or /openai/v1 are preserved.
		if (string.IsNullOrEmpty(uri.AbsolutePath.Trim('/'))) {
			url += "/v1";
		}

		return new Uri($"{url}/{resource}");
	}

	public static List<ChatMessage> BuildMessages(
		AiClientProfile profile,
		IReadOnlyList<ChatMessage> messages) {

		var result = new List<ChatMessage>();

		if (!string.IsNullOrWhiteSpace(profile.SystemPrompt)) {
			result.Add(new ChatMessage("system", profile.SystemPrompt));
		}

		foreach (var message in messages) {
			var role = message.Role.ToLowerInvariant();

			if (role == "system") {
				continue;
			}

			if (role is not ("user" or "assistant" or "developer")) {
				throw new InvalidOperationException(
					"An unsupported message role was passed to the provider.");
			}

			result.Add(new ChatMessage(role, message.Content));
		}

		return result;
	}

	// Never prints the key itself - only where it's supposed to come from,
	// and (for an env var) whether this process can actually see it right
	// now, which is the single most common cause of "it's set but still
	// 401s" (set in a different shell/session than the one running this).
	public static string DescribeKeySource(AiClientProfile profile) {
		if (!string.IsNullOrWhiteSpace(profile.ApiKeyEnvironmentVariable)) {
			var isSet = !string.IsNullOrWhiteSpace(
				Environment.GetEnvironmentVariable(profile.ApiKeyEnvironmentVariable));

			return $"This profile reads its key from the environment " +
				$"variable {profile.ApiKeyEnvironmentVariable}, which is " +
				(isSet
					? "set in this process."
					: "NOT set in this process - that's likely the problem. " +
						"Setting it in another terminal doesn't reach an " +
						"already-running Alexander.");
		}

		if (!string.IsNullOrWhiteSpace(profile.ApiKey)) {
			return KeyProtection.IsAvailable
				? "This profile has a key saved, encrypted for this Windows account (value hidden)."
				: "This profile has a literal key saved (value hidden).";
		}

		if (profile.KeyUnreadable) {
			return "This profile's saved key was encrypted by another Windows account or PC and can't be read here - set it again.";
		}

		return "This profile has no key configured at all.";
	}

	// The provider's ID for one request, for its support or logs: Anthropic's
	// "request-id", OpenAI's "x-request-id".
	public static string? RequestId(HttpResponseMessage response) {
		foreach (var name in new[] { "request-id", "x-request-id" }) {
			if (response.Headers.TryGetValues(name, out var values) && values.FirstOrDefault() is { Length: > 0 } id) {
				return id;
			}
		}

		return null;
	}

	public static async Task<JsonDocument> PostAsync(
		IHttpClientFactory httpClientFactory,
		AiClientProfile profile,
		string resource,
		object payload,
		CancellationToken cancellationToken,
		Action<HttpRequestMessage>? configureRequest = null,
		Action<HttpResponseMessage>? inspectResponse = null) {

		using var client = httpClientFactory.CreateClient("Ai");

		using var request = new HttpRequestMessage(
			HttpMethod.Post,
			Endpoint(profile.BaseUrl, resource)) {

			Content = JsonContent.Create(payload)
		};

		ApplyAuthentication(request, profile);
		configureRequest?.Invoke(request);

		return await SendAsync(client, request, profile, cancellationToken, inspectResponse);
	}

	public static async Task<JsonDocument> GetAsync(
		IHttpClientFactory httpClientFactory,
		AiClientProfile profile,
		string resource,
		CancellationToken cancellationToken,
		Action<HttpRequestMessage>? configureRequest = null) {

		using var client = httpClientFactory.CreateClient("Ai");

		using var request = new HttpRequestMessage(
			HttpMethod.Get,
			Endpoint(profile.BaseUrl, resource));

		ApplyAuthentication(request, profile);
		configureRequest?.Invoke(request);

		return await SendAsync(client, request, profile, cancellationToken);
	}

	// Pulls the "id" field out of a { "data": [ { "id": "..." }, ... ] }
	// response - the shape both the OpenAI and Anthropic /v1/models
	// endpoints share.
	public static IReadOnlyList<string> ParseModelIds(JsonDocument document) {
		var ids = new List<string>();

		if (document.RootElement.TryGetProperty("data", out var data)
			&& data.ValueKind == JsonValueKind.Array) {

			foreach (var item in data.EnumerateArray()) {
				if (item.TryGetProperty("id", out var id)
					&& id.ValueKind == JsonValueKind.String
					&& !string.IsNullOrWhiteSpace(id.GetString())) {

					ids.Add(id.GetString()!);
				}
			}
		}

		ids.Sort(StringComparer.OrdinalIgnoreCase);
		return ids;
	}

	// Resolves the API key (literal or from an environment variable) and
	// attaches whatever headers this provider's auth scheme needs. Shared
	// by every request kind (send, list models, ...) so they can never
	// drift out of sync with each other.
	private static void ApplyAuthentication(
		HttpRequestMessage request,
		AiClientProfile profile) {

		var apiKey = profile.ApiKey;

		if (!string.IsNullOrWhiteSpace(profile.ApiKeyEnvironmentVariable)) {
			apiKey = Environment.GetEnvironmentVariable(
				profile.ApiKeyEnvironmentVariable);

			if (string.IsNullOrWhiteSpace(apiKey)) {
				throw new InvalidOperationException(
					$"Environment variable '{profile.ApiKeyEnvironmentVariable}' " +
					"is missing or empty.");
			}
		}

		var isClaude = string.Equals(
			profile.Provider,
			"claude",
			StringComparison.OrdinalIgnoreCase);

		if (string.IsNullOrWhiteSpace(apiKey) && profile.KeyUnreadable) {
			throw new InvalidOperationException(
				$"The key saved for '{profile.Id}' was encrypted by another Windows account or PC and can't be read here. " +
				$"Set it again: /ai set --id {profile.Id} --api-key (you'll be asked for it, hidden).");
		}

		if (string.IsNullOrWhiteSpace(apiKey)
			&& (isClaude
				|| string.Equals(
					profile.Provider,
					"openai",
					StringComparison.OrdinalIgnoreCase))) {

			throw new InvalidOperationException(
				isClaude
					? "No API key is configured. Set ANTHROPIC_API_KEY " +
						"or configure the selected client profile."
					: "No API key is configured. Set OPENAI_API_KEY " +
						"or configure the selected client profile.");
		}

		if (isClaude) {
			// The Anthropic API authenticates via a plain header, not Bearer.
			if (!string.IsNullOrWhiteSpace(apiKey)) {
				request.Headers.Add("x-api-key", apiKey);
			}
		} else {
			if (!string.IsNullOrWhiteSpace(apiKey)) {
				request.Headers.Authorization =
					new AuthenticationHeaderValue("Bearer", apiKey);
			}

			if (!string.IsNullOrWhiteSpace(profile.OrganizationId)) {
				request.Headers.Add(
					"OpenAI-Organization",
					profile.OrganizationId);
			}

			if (!string.IsNullOrWhiteSpace(profile.ProjectId)) {
				request.Headers.Add("OpenAI-Project", profile.ProjectId);
			}
		}
	}

	private static async Task<JsonDocument> SendAsync(
		HttpClient client,
		HttpRequestMessage request,
		AiClientProfile profile,
		CancellationToken cancellationToken,
		Action<HttpResponseMessage>? inspectResponse = null) {

		using var response = await client.SendAsync(request, cancellationToken);

		if (!response.IsSuccessStatusCode) {
			var failure = await FailureAsync(response, cancellationToken);
			AiRateLimits.Record(profile, response, failure.RetryAfter);
			throw failure;
		}

		AiRateLimits.Record(profile, response);
		inspectResponse?.Invoke(response);

		var body = await response.Content.ReadAsStringAsync(cancellationToken);

		return JsonDocument.Parse(body);
	}

	// Says what kind of refusal it was and whether waiting helps. Only the
	// provider's error type is shown, never its message text (it can echo
	// request content or account details); the message is only searched
	// for the out-of-credit wording, since Anthropic reports a low balance
	// as a plain 400 invalid_request_error.
	private static async Task<AiRequestException> FailureAsync(HttpResponseMessage response, CancellationToken cancellationToken) {
		var status = response.StatusCode;
		string? type = null;
		var mentionsCredit = false;

		try {
			var body = await response.Content.ReadAsStringAsync(cancellationToken);

			if (body.Length < 65_536) {
				using var document = JsonDocument.Parse(body);

				if (document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object) {
					// OpenAI puts the specific reason in code, Anthropic in type.
					type = Text(error, "code") ?? Text(error, "type");

					mentionsCredit = Text(error, "message") is { } said
						&& (said.Contains("credit balance", StringComparison.OrdinalIgnoreCase)
							|| said.Contains("billing", StringComparison.OrdinalIgnoreCase)
							|| said.Contains("quota", StringComparison.OrdinalIgnoreCase));
				}
			}
		}
		catch (JsonException) {
			// Not JSON: the status code alone has to do.
		}

		type = type is not null && type.Length <= 64 && type.All(character => char.IsLetterOrDigit(character) || character is '_' or '-' or '.')
			? type
			: null;

		var failure =
			(int)status == 402 || mentionsCredit || type is "insufficient_quota" or "billing_hard_limit_reached" or "billing_not_active"
				? AiFailure.OutOfCredit
			: status == HttpStatusCode.TooManyRequests || type is "rate_limit_error" or "rate_limit_exceeded"
				? AiFailure.RateLimited
			: (int)status is 529 or 503 || type is "overloaded_error"
				? AiFailure.Overloaded
			: AiFailure.Other;

		var retryAfter = response.Headers.RetryAfter is { } header
			? header.Delta ?? (header.Date is { } date ? date - DateTimeOffset.UtcNow : null)
			: null;

		if (retryAfter < TimeSpan.Zero) {
			retryAfter = TimeSpan.Zero;
		}

		var code = $"HTTP {(int)status}{(type is null ? "" : $", {type}")}";

		var message = failure switch {
			AiFailure.OutOfCredit =>
				$"The AI provider says this account is out of credit or over its plan or spending limit ({code}). " +
				"Waiting won't help: add credit or raise the limit in the provider's console.",
			AiFailure.RateLimited =>
				$"The AI provider's rate limit was reached ({code}). " +
				(retryAfter is { } wait ? $"It asks to wait {Math.Ceiling(wait.TotalSeconds):0} s before trying again." : "Wait a little and try again."),
			AiFailure.Overloaded =>
				$"The AI provider is overloaded right now ({code}). Try again shortly.",
			_ =>
				$"AI request failed with {code} ({status})."
		};

		return new AiRequestException(status, message, failure, type, retryAfter);

		static string? Text(JsonElement element, string name) {
			return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
		}
	}
}

#endregion
// AI - END
//
