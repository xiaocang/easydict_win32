using System.Text.Json;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Easydict.SidecarClient.Protocol;

var shutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

// EasyDict's own GitHub OAuth App, so the device-code page shows "Easydict" instead of
// "GitHub Copilot CLI". A client id is public by design (it ships inside the binary); the
// device-code flow does not use a client secret, so none is configured or stored anywhere.
const string CopilotGitHubClientId = "Ov23lijJotIKKCP22gh9";

CopilotClient? client = null;
CopilotSession? session = null;
Task? translationTask = null;
CancellationTokenSource? translationCts = null;
string? activeTranslationRequestId = null;
CopilotSession? loginSession = null;
string? loginFlowId = null;
ProxySettings proxy = ProxySettings.None;

await WriteEventAsync(WorkerEvents.Ready, new ReadyEventData
{
    WorkerKind = "copilot",
    WorkerVersion = typeof(Program).Assembly.GetName().Version?.ToString() ?? "0.0.0",
    ProtocolVersion = WorkerProtocolVersion.Current,
    Capabilities = [WorkerMethods.Configure, WorkerMethods.Cancel, WorkerMethods.Shutdown, "copilot.login", "copilot.login.begin", "copilot.login.advance", "copilot.login.cancel", "copilot.logout", "copilot.list_models", "copilot.complete", "copilot.translate"]
});

using var reader = new StreamReader(Console.OpenStandardInput(), leaveOpen: true);
while (await reader.ReadLineAsync() is { } line)
{
    if (string.IsNullOrWhiteSpace(line)) continue;
    IpcRequest? request;
    try { request = JsonLineSerializer.Deserialize<IpcRequest>(line); }
    catch (Exception ex)
    {
        await WriteResponseAsync(null, null, ex.Message);
        continue;
    }

    try
    {
        if (request is null) throw new InvalidOperationException("Invalid JSON request");
        object? result = null;

        if (request.Method == WorkerMethods.Configure)
        {
            // The host ships the user's proxy here; the Copilot runtime resolves its own network
            // stack, so this is the only way to make sign-in, model listing and translation honour
            // the proxy configured in Easydict instead of requiring a system-wide one.
            if (request.Params is JsonElement configureJson &&
                configureJson.ValueKind == JsonValueKind.Object &&
                configureJson.TryGetProperty("settings", out var settingsJson) &&
                settingsJson.ValueKind == JsonValueKind.Object)
            {
                proxy = ProxySettings.FromSnapshot(
                    settingsJson.Deserialize<SettingsSnapshot>(
                        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })
                        ?? new SettingsSnapshot());
            }
            result = new { ok = true };
        }
        else if (request.Method == "copilot.login")
        {
            client ??= CreateClient();
            await client.StartAsync();
            var status = await client.GetAuthStatusAsync();
            var models = status.IsAuthenticated ? await client.ListModelsAsync() : [];
            result = new
            {
                authenticated = status.IsAuthenticated,
                login = status.Login,
                authType = status.AuthType,
                models = models.Select(m => new { id = m.Id, name = m.Name, provider = m.Provider?.Id }).ToArray()
            };
        }
        else if (request.Method == "copilot.login.begin")
        {
            var testLogin = string.Equals(
                Environment.GetEnvironmentVariable("EASYDICT_COPILOT_LOGIN_TEST"),
                "1",
                StringComparison.Ordinal);
            if (testLogin)
            {
                loginFlowId = "test-login-flow";
                await Console.Error.WriteLineAsync("Copilot test login: BeginAsync requested");
                result = new
                {
                    flowId = loginFlowId,
                    kind = "deviceCode",
                    expiresIn = 300,
                    interval = 1,
                    userCode = "TEST-CODE",
                    verificationUri = "https://github.com/login/device"
                };
            }
            else
            {
            client ??= CreateClient();
            await client.StartAsync();

            await StopLoginSessionAsync();
            loginSession = await client.CreateSessionAsync(new CreateSessionOptions
            {
                Tools = new SessionToolOptions { AvailableTools = new ToolSet() }
            });

            var begun = await loginSession.Rpc.Accounts.Login.BeginAsync(
                LoginProviderKind.GitHub,
                AuthLoginMethod.DeviceCode,
                null,
                null,
                CancellationToken.None);
            loginFlowId = begun.FlowId;

            var step = begun.Step;
            var stepKind = step.Kind;
            result = step switch
            {
                AuthLoginStepDeviceCode deviceCode => new
                {
                    flowId = begun.FlowId,
                    kind = stepKind,
                    expiresIn = deviceCode.ExpiresIn,
                    interval = deviceCode.Interval,
                    userCode = deviceCode.UserCode,
                    verificationUri = deviceCode.VerificationUri
                },
                AuthLoginStepOpenUrl openUrl => new
                {
                    flowId = begun.FlowId,
                    kind = stepKind,
                    verificationUri = openUrl.Url
                },
                _ => new { flowId = begun.FlowId, kind = stepKind }
            };
            }
        }
        else if (request.Method == "copilot.login.advance")
        {
            var testLogin = string.Equals(
                Environment.GetEnvironmentVariable("EASYDICT_COPILOT_LOGIN_TEST"),
                "1",
                StringComparison.Ordinal);
            if (testLogin)
            {
                await Console.Error.WriteLineAsync("Copilot test login: AdvanceAsync requested");
                result = new
                {
                    kind = "deviceCode",
                    authenticated = false,
                    expiresIn = 300,
                    interval = 1,
                    userCode = "TEST-CODE",
                    verificationUri = "https://github.com/login/device",
                    models = Array.Empty<object>()
                };
            }
            else
            {
            if (loginSession is null || string.IsNullOrWhiteSpace(loginFlowId))
                throw new InvalidOperationException("No active Copilot login flow");
            string? input = null;
            if (request.Params is JsonElement advanceJson &&
                advanceJson.ValueKind == JsonValueKind.Object &&
                advanceJson.TryGetProperty("input", out var inputJson))
            {
                input = inputJson.ValueKind == JsonValueKind.String
                    ? inputJson.GetString()
                    : null;
            }

            var step = await loginSession.Rpc.Accounts.Login.AdvanceAsync(
                loginFlowId,
                input,
                CancellationToken.None);

            // A completed step does not always mean "signed in": the SDK reports
            // needs-account-selection (credentials saved, pick an account) and
            // needs-plaintext-consent (storage decision) through the same variant. Both are
            // resolvable by advancing once more with the user's decision, so do that here
            // instead of letting the host render them as a failed sign-in.
            var plaintextConsentRequired = false;
            for (var resolve = 0; resolve < 3; resolve++)
            {
                if (step is not AuthLoginStepCompleted pending
                    || pending.Result.Status == AuthLoginResultStatus.Completed)
                {
                    break;
                }

                if (pending.Result.Status == AuthLoginResultStatus.NeedsAccountSelection)
                {
                    var accountId = pending.Result.Accounts?
                        .FirstOrDefault(account => !string.IsNullOrWhiteSpace(account.AccountId))?
                        .AccountId;
                    if (string.IsNullOrWhiteSpace(accountId)) break;
                    step = await loginSession.Rpc.Accounts.Login.AdvanceAsync(
                        loginFlowId,
                        accountId,
                        CancellationToken.None);
                }
                else if (pending.Result.Status == AuthLoginResultStatus.NeedsPlaintextConsent)
                {
                    // EasyDict never stores the credential in plaintext, and the session-scoped
                    // advance has no consent argument. Stop here and report one actionable error,
                    // instead of letting the poll loop spin until the device code expires.
                    plaintextConsentRequired = true;
                    break;
                }
                else
                {
                    break;
                }
            }

            if (plaintextConsentRequired)
            {
                result = new
                {
                    kind = step.Kind,
                    authenticated = false,
                    error = "GitHub authorized the account, but no secure credential store was available. " +
                            "The token was not saved; nothing was stored in plaintext."
                };
                await WriteResponseAsync(request.Id, result, null);
                await StopLoginSessionAsync();
                loginFlowId = null;
                continue;
            }

            object stepResult = step switch
            {
                AuthLoginStepCompleted completed => new
                {
                    kind = step.Kind,
                    authenticated = completed.Result.Status == AuthLoginResultStatus.Completed,
                    login = completed.Result.Login,
                    accounts = (completed.Result.Accounts ?? [])
                        .Select(a => new { id = a.AccountId, host = a.Host, login = a.Login }).ToArray()
                },
                AuthLoginStepDeviceCode deviceCode => new
                {
                    kind = step.Kind,
                    expiresIn = deviceCode.ExpiresIn,
                    interval = deviceCode.Interval,
                    userCode = deviceCode.UserCode,
                    verificationUri = deviceCode.VerificationUri
                },
                AuthLoginStepOpenUrl openUrl => new { kind = step.Kind, verificationUri = openUrl.Url },
                AuthLoginStepError error => new { kind = step.Kind, error = error.Message },
                _ => new { kind = step.Kind }
            };
            result = stepResult;

            if (step is AuthLoginStepCompleted completedStep)
            {
                // The flow is terminal only when it actually completed. A pending
                // account/consent decision must keep the flow alive for the next advance.
                if (completedStep.Result.Status != AuthLoginResultStatus.Completed)
                {
                    result = stepResult;
                    await WriteResponseAsync(request.Id, result, null);
                    continue;
                }

                // Trust the completed step: the device authorization just succeeded, so a
                // fresh GetAuthStatusAsync that has not observed the persisted credential yet
                // must not flip the UI back to "not signed in". Status is enrichment only.
                string? login = completedStep.Result.Login;
                string? authType = null;
                var status = await TryGetAuthStatusAsync();
                if (status is { } observed)
                {
                    login ??= observed.Login;
                    authType = observed.AuthType;
                }

                var models = await TryListModelsAsync();
                result = new
                {
                    kind = step.Kind,
                    authenticated = true,
                    login,
                    authType,
                    models = models.Select(m => new { id = m.Id, name = m.Name, provider = m.Provider?.Id }).ToArray()
                };
                await StopLoginSessionAsync();
                loginFlowId = null;
            }
            }
        }
        else if (request.Method == "copilot.logout")
        {
            client ??= CreateClient();
            await client.StartAsync();
            await StopLoginSessionAsync();
            loginFlowId = null;

            // Only a Copilot-managed identity can be removed here. The client is created with
            // UseLoggedInUser = false, so an environment variable or GitHub CLI credential is
            // never adopted and cannot leak into (or be deleted by) this sign-out.
            var signedOut = await client.Rpc.Account.LogoutCurrentAsync();
            var status = await client.GetAuthStatusAsync();
            var models = status.IsAuthenticated ? await client.ListModelsAsync() : [];
            result = new
            {
                signedOut,
                authenticated = status.IsAuthenticated,
                login = status.Login,
                authType = status.AuthType,
                models = models.Select(m => new { id = m.Id, name = m.Name, provider = m.Provider?.Id }).ToArray()
            };
        }
        else if (request.Method == "copilot.login.cancel")
        {
            if (loginSession is not null && !string.IsNullOrWhiteSpace(loginFlowId))
                await loginSession.Rpc.Accounts.Login.CancelAsync(loginFlowId, CancellationToken.None);
            await StopLoginSessionAsync();
            loginFlowId = null;
            result = new { cancelled = true };
        }
        else if (request.Method == "copilot.list_models")
        {
            client ??= CreateClient();
            await client.StartAsync();
            var status = await client.GetAuthStatusAsync();
            if (!status.IsAuthenticated)
                throw new InvalidOperationException("Copilot is not signed in");
            var models = await client.ListModelsAsync();
            result = new { models = models.Select(m => new { id = m.Id, name = m.Name, provider = m.Provider?.Id }).ToArray() };
        }
        else if (request.Method == "copilot.complete")
        {
            if (request.Params is not JsonElement completeJson)
                throw new InvalidOperationException("copilot.complete requires params");
            var prompt = completeJson.TryGetProperty("prompt", out var promptJson)
                ? promptJson.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(prompt)) throw new InvalidOperationException("prompt is required");
            var model = completeJson.TryGetProperty("model", out var completeModelJson)
                ? completeModelJson.GetString() ?? "auto"
                : "auto";

            client ??= CreateClient();
            await client.StartAsync();
            await using var completion = await client.CreateSessionAsync(new CreateSessionOptions
            {
                Model = model,
                Tools = new SessionToolOptions { AvailableTools = new ToolSet() }
            });
            var response = await completion.SendAndWaitAsync(prompt);
            result = new { text = response?.Data.Content ?? string.Empty };
        }
        else if (request.Method == "copilot.translate")
        {
            if (request.Params is not JsonElement paramsJson)
                throw new InvalidOperationException("copilot.translate requires params");
            var prompt = paramsJson.GetProperty("prompt").GetString();
            var model = paramsJson.TryGetProperty("model", out var modelJson)
                ? modelJson.GetString() ?? "auto"
                : "auto";
            if (string.IsNullOrWhiteSpace(prompt)) throw new InvalidOperationException("prompt is required");

            client ??= CreateClient();
            await client.StartAsync();
            await StopSessionAsync();
            session = await client.CreateSessionAsync(new CreateSessionOptions
            {
                Model = model,
                Tools = new SessionToolOptions { AvailableTools = new ToolSet() }
            });
            var requestId = request.Id;
            activeTranslationRequestId = requestId;
            var activeSession = session;
            translationCts = new CancellationTokenSource();
            translationTask = RunTranslationAsync(activeSession, prompt, requestId, translationCts.Token);
            await Task.Yield();
            continue;
        }
        else if (request.Method == WorkerMethods.Cancel)
        {
            var targetRequestId = GetCancelTargetRequestId(request);
            if (translationTask is not null
                && (string.IsNullOrWhiteSpace(targetRequestId)
                    || string.Equals(targetRequestId, activeTranslationRequestId, StringComparison.Ordinal)))
            {
                var targetSession = session;
                translationCts?.Cancel();
                if (targetSession is not null)
                    await targetSession.AbortAsync(CancellationToken.None);
                translationTask = null;
                translationCts?.Dispose();
                translationCts = null;
                activeTranslationRequestId = null;
                await StopSessionAsync();
            }
            result = new { cancelled = true };
        }
        else if (request.Method == WorkerMethods.Shutdown)
        {
            await StopLoginSessionAsync();
            await StopSessionAsync();
            if (client is not null) await client.StopAsync();
            result = new { ok = true };
            await WriteResponseAsync(request.Id, result, null);
            break;
        }
        else
        {
            throw new InvalidOperationException($"Unknown method: {request.Method}");
        }

        await WriteResponseAsync(request.Id, result, null);
    }
    catch (OperationCanceledException)
    {
        await WriteResponseAsync(request?.Id, null, "cancelled");
    }
    catch (Exception ex)
    {
        await WriteResponseAsync(request?.Id, null, ex.Message);
    }
}

await StopLoginSessionAsync();
await StopSessionAsync();
if (client is not null) await client.StopAsync();
return 0;

CopilotClient CreateClient()
{
    var baseDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Easydict",
        "Copilot",
        "copilot-session");
    Directory.CreateDirectory(baseDirectory);
    return new CopilotClient(new CopilotClientOptions
    {
        Mode = CopilotClientMode.Empty,
        Runtime = RuntimeConnection.ForInProcess(baseDirectory),
        Network = proxy.CreateNetworkConfig(),
        // EasyDict owns its Copilot sign-in so the same account can be signed out from
        // Settings. Adopting the machine's GitHub CLI credential made sign-out impossible:
        // the runtime refuses to delete credentials it does not manage.
        GitHub = new ClientGitHubOptions
        {
            UseLoggedInUser = false,
            ClientId = CopilotGitHubClientId
        }
    });
}

async Task RunTranslationAsync(
    CopilotSession activeSession,
    string prompt,
    string? requestId,
    CancellationToken cancellationToken)
{
    try
    {
        var response = await activeSession.SendAndWaitAsync(prompt, cancellationToken: cancellationToken);
        await WriteResponseAsync(
            requestId,
            new { text = response?.Data.Content ?? string.Empty, requestId },
            null);
    }
    catch (OperationCanceledException)
    {
        await WriteResponseAsync(requestId, null, "cancelled");
    }
    catch (Exception ex)
    {
        await WriteResponseAsync(requestId, null, ex.Message);
    }
    finally
    {
        if (ReferenceEquals(session, activeSession))
        {
            await StopSessionAsync();
        }
        translationTask = null;
        activeTranslationRequestId = null;
    }
}

string? GetCancelTargetRequestId(IpcRequest request)
{
    if (request.Params is not JsonElement cancelJson)
        return null;
    if (!cancelJson.TryGetProperty("targetRequestId", out var target))
        return null;
    return target.GetString();
}

async Task StopSessionAsync()
{
    if (session is null) return;
    await session.DisposeAsync();
    session = null;
}

async Task StopLoginSessionAsync()
{
    if (loginSession is null) return;
    await loginSession.DisposeAsync();
    loginSession = null;
}

async Task<GetAuthStatusResponse?> TryGetAuthStatusAsync()
{
    if (client is null) return null;
    try
    {
        return await client.GetAuthStatusAsync();
    }
    catch (Exception ex)
    {
        await Console.Error.WriteLineAsync($"Copilot auth status probe failed: {ex.Message}");
        return null;
    }
}

async Task<IList<Model>> TryListModelsAsync()
{
    if (client is null) return [];
    try
    {
        return await client.ListModelsAsync();
    }
    catch (Exception ex)
    {
        await Console.Error.WriteLineAsync($"Copilot model listing failed: {ex.Message}");
        return [];
    }
}

async Task WriteEventAsync(string eventName, object payload)
{
    await Console.Out.WriteLineAsync(JsonLineSerializer.SerializeLine(new IpcEvent
    {
        Event = eventName,
        Data = JsonSerializer.SerializeToElement(payload)
    }));
    await Console.Out.FlushAsync();
}

async Task WriteResponseAsync(string? id, object? result, string? error)
{
    var response = new IpcResponse
    {
        Id = id,
        Result = result is null ? null : JsonSerializer.SerializeToElement(result),
        Error = error is null ? null : new IpcError { Code = "service_error", Message = error }
    };
    await Console.Out.WriteLineAsync(JsonLineSerializer.SerializeLine(response));
    await Console.Out.FlushAsync();
}

sealed record ProxySettings(
    bool Enabled,
    Uri? Uri,
    bool BypassLocal,
    IReadOnlyList<string> BypassPatterns)
{
    public static ProxySettings None { get; } =
        new(false, null, false, Array.Empty<string>());

    public static ProxySettings FromSnapshot(SettingsSnapshot snapshot)
    {
        Uri? proxyUri = null;
        if (snapshot.ProxyEnabled == true
            && Uri.TryCreate(snapshot.ProxyUri, UriKind.Absolute, out var parsed))
        {
            proxyUri = parsed;
        }

        return new ProxySettings(
            proxyUri is not null,
            proxyUri,
            snapshot.ProxyBypassLocal ?? false,
            snapshot.ProxyBypassList ?? Array.Empty<string>());
    }

    public NetworkConfig CreateNetworkConfig()
    {
        if (!Enabled || Uri is null)
        {
            return new NetworkConfig();
        }

        var proxyUri = Uri;
        var proxyEndpoint = ProxyEndpointFormat.BuildProxyEndpoint(proxyUri);

        return new NetworkConfig
        {
            Scope = NetworkScope.Runtime,
            ResolveProxy = (request, cancellationToken) =>
            {
                if (ShouldBypass(request.Url))
                {
                    return Task.FromResult<string?>("DIRECT");
                }

                return Task.FromResult<string?>(proxyEndpoint);
            },
            AuthenticateBasic = (request, cancellationToken) =>
            {
                var userInfo = proxyUri.UserInfo;
                if (string.IsNullOrEmpty(userInfo) || !userInfo.Contains(':'))
                {
                    return Task.FromResult<NetworkAuthenticateBasicResult?>(new());
                }

                var parts = userInfo.Split(':', 2);
                return Task.FromResult<NetworkAuthenticateBasicResult?>(new NetworkAuthenticateBasicResult
                {
                    Username = Uri.UnescapeDataString(parts[0]),
                    Password = Uri.UnescapeDataString(parts[1])
                });
            }
        };
    }

    private bool ShouldBypass(string targetUrl)
    {
        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var target))
        {
            return false;
        }

        if (BypassLocal && IsLocalHost(target.Host))
        {
            return true;
        }

        var matchTarget = $"{target.Scheme}://{target.Host}{(target.IsDefaultPort ? string.Empty : ":" + target.Port)}";
        return BypassPatterns.Any(pattern =>
            System.Text.RegularExpressions.Regex.IsMatch(
                matchTarget,
                pattern,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase));
    }

    private static bool IsLocalHost(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!host.Contains('.') && System.Net.IPAddress.TryParse(host, out _))
        {
            return true;
        }

        return System.Net.IPAddress.TryParse(host, out var address)
            && System.Net.IPAddress.IsLoopback(address);
    }
}
