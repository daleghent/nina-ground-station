using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using DaleGhent.NINA.GroundStation.Config;
using DaleGhent.NINA.GroundStation.Email;
using DaleGhent.NINA.GroundStation.FailuresToEmailTrigger;
using DaleGhent.NINA.GroundStation.SendToEmail;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using MimeKit;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NINA.Profile;
using NINA.Profile.Interfaces;
using NINA.Sequencer;
using NINA.Sequencer.Container;
using NINA.Sequencer.Utility;
using NSubstitute;
using NUnit.Framework;
using Plugin = DaleGhent.NINA.GroundStation.GroundStation;

namespace GroundStation.Tests;

public class EmailTests : ProfileTestBase {
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    [TestCase(EmailProvider.Gmail)]
    [TestCase(EmailProvider.Outlook)]
    public async Task SendsOriginalMimeWithProviderEncodingAndBearer(EmailProvider provider) {
        using var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse("sender@example.net"));
        message.Sender = MailboxAddress.Parse("agent@example.net");
        message.ResentFrom.Add(MailboxAddress.Parse("resender@example.net"));
        message.ResentSender = MailboxAddress.Parse("resent-agent@example.net");
        message.ReplyTo.Add(MailboxAddress.Parse("reply@example.net"));
        message.To.AddRange(InternetAddressList.Parse("one@example.org, two@example.org"));
        message.Headers.Add("X-Mailer", "Ground Station");
        message.Subject = "Observation complete ✨";
        var enclosed = new MimeMessage { Body = new TextPart("plain") { Text = "Original observation" } };
        enclosed.From.Add(MailboxAddress.Parse("original@example.net"));
        message.Body = new Multipart("mixed") {
            new TextPart("plain") { Text = "M31 at 42°" },
            new MessagePart { Message = enclosed, ContentDisposition = new ContentDisposition("attachment") }
        };
        using var transport = new HttpClient(new Handler(async (request, ct) => {
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Post));
            Assert.That(request.Headers.Authorization.ToString(), Is.EqualTo("Bearer test-access"));
            string encoded = await request.Content.ReadAsStringAsync(ct);
            if (provider == EmailProvider.Gmail) {
                Assert.That(request.RequestUri.AbsoluteUri, Is.EqualTo("https://gmail.googleapis.com/gmail/v1/users/me/messages/send"));
                Assert.That(request.Content.Headers.ContentType.MediaType, Is.EqualTo("application/json"));
                encoded = (string)JObject.Parse(encoded)["raw"];
                Assert.That(encoded, Does.Match(@"^[\w-]+$"));
                encoded = encoded.Replace('-', '+').Replace('_', '/');
                encoded = encoded.PadRight((encoded.Length + 3) / 4 * 4, '=');
            } else {
                Assert.That(request.RequestUri.AbsoluteUri, Is.EqualTo("https://graph.microsoft.com/v1.0/me/sendMail"));
                Assert.That(request.Content.Headers.ContentType.MediaType, Is.EqualTo("text/plain"));
            }
            using var stream = new MemoryStream(Convert.FromBase64String(encoded));
            using var received = MimeMessage.Load(stream);
            foreach (var header in new[] { HeaderId.From, HeaderId.Sender, HeaderId.ResentFrom, HeaderId.ResentSender }) {
                Assert.That(received.Headers[header], provider == EmailProvider.Outlook ? Is.Null : Is.EqualTo(message.Headers[header]), header.ToString());
            }
            Assert.That(received.ReplyTo.ToString(), Is.EqualTo(message.ReplyTo.ToString()));
            Assert.That(received.To.ToString(), Is.EqualTo(message.To.ToString()));
            Assert.That(received.Subject, Is.EqualTo(message.Subject));
            Assert.That(received.TextBody.TrimEnd(), Is.EqualTo("M31 at 42°"));
            var attachment = (MessagePart)received.Attachments.Single();
            Assert.That(attachment.Message.From.ToString(), Is.EqualTo("original@example.net"));
            Assert.That(received.Headers["X-Mailer"], Is.EqualTo("Ground Station"));
            return new HttpResponseMessage(provider == EmailProvider.Gmail ? HttpStatusCode.OK : HttpStatusCode.Accepted);
        }));
        await EmailCommon.SendCloudAsync(provider, message, transport, (refresh, _) => {
            Assert.That(refresh, Is.False);
            return Task.FromResult("test-access");
        }, default);
    }

    [Test]
    public async Task OutlookNotificationLeavesSenderSelectionToGraph() {
        var to = InternetAddressList.Parse("Observer <one@example.net>, two@example.org");
        using var transport = new HttpClient(new Handler(async (request, ct) => {
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Post));
            Assert.That(request.RequestUri.AbsoluteUri, Is.EqualTo("https://graph.microsoft.com/v1.0/me/sendMail"));
            Assert.That(request.Content.Headers.ContentType.MediaType, Is.EqualTo("application/json"));
            Assert.That(request.Headers.Authorization.ToString(), Is.EqualTo("Bearer test-access"));
            var message = (JObject)JObject.Parse(await request.Content.ReadAsStringAsync(ct))["message"];
            Assert.That((string)message["subject"], Is.EqualTo("M31 ✨"));
            Assert.That((string)message["body"]["contentType"], Is.EqualTo("Text"));
            Assert.That((string)message["body"]["content"], Is.EqualTo("Line 1\nLine 2"));
            Assert.That(message["toRecipients"].Select(r => (string)r["emailAddress"]["address"]),
                Is.EqualTo(new[] { "one@example.net", "two@example.org" }));
            Assert.That((string)message["toRecipients"][0]["emailAddress"]["name"], Is.EqualTo("Observer"));
            Assert.That((string)message["internetMessageHeaders"][0]["name"], Is.EqualTo("x-mailer"));
            Assert.That(message.Property("sender"), Is.Null);
            Assert.That(message.Property("from"), Is.Null);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }));
        await EmailCommon.SendOutlookNotificationAsync(to, "M31 ✨", "Line 1\nLine 2", transport,
            (_, _) => Task.FromResult("test-access"), default);
    }

    [Test]
    public async Task RefreshesOnceOnRejectionAndHonorsThrottling() {
        var responses = new Queue<HttpStatusCode>([HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests, HttpStatusCode.Accepted]);
        var refreshes = new List<bool>();
        using var message = new MimeMessage();
        using var transport = new HttpClient(new Handler((request, _) => {
            Assert.That(request.Headers.Authorization.Parameter, Is.EqualTo(responses.Count == 3 ? "original" : "fresh"));
            var response = new HttpResponseMessage(responses.Dequeue());
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return Task.FromResult(response);
        }));
        await EmailCommon.SendCloudAsync(EmailProvider.Outlook, message, transport, (refresh, _) => {
            refreshes.Add(refresh);
            return Task.FromResult(refresh ? "fresh" : "original");
        }, default);
        Assert.That(refreshes, Is.EqualTo(new[] { false, true }));
        Assert.That(responses, Is.Empty);
    }

    [TestCase(HttpStatusCode.Unauthorized, 2)]
    [TestCase(HttpStatusCode.ServiceUnavailable, 1)]
    [TestCase(HttpStatusCode.Forbidden, 1)]
    public void StopsAfterPermanentOrAmbiguousFailure(HttpStatusCode status, int expectedAttempts) {
        using var message = new MimeMessage();
        var attempts = 0;
        using var transport = new HttpClient(new Handler((_, _) => {
            attempts++;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("private provider detail") });
        }));
        var error = Assert.CatchAsync(async () => await EmailCommon.SendCloudAsync(EmailProvider.Gmail, message, transport,
            (_, _) => Task.FromResult("private-access-token"), default));
        Assert.That(error.Message, Does.Not.Contain("private"));
        if (status == HttpStatusCode.Unauthorized) Assert.That(error.Message, Does.Contain("Reconnect Gmail"));
        Assert.That(attempts, Is.EqualTo(expectedAttempts));
    }

    [TestCase("MailboxNotEnabledForRESTAPI", "can open its mailbox")]
    [TestCase("ErrorNonExistentMailbox", "intended inbox")]
    [TestCase("ErrorSendAsDenied", "default sender")]
    public void OutlookRejectionIncludesGraphCodesAndRequestId(string graphCode, string expectedGuidance) {
        const string requestId = "6f4c8dfd-7f0d-4af1-9fe7-7f4c77e7f262";
        var json = new JObject {
            ["error"] = new JObject {
                ["code"] = "ResourceNotFound", ["message"] = "private provider detail",
                ["innerError"] = new JObject { ["code"] = graphCode, ["request-id"] = requestId }
            }
        }.ToString();
        using var message = new MimeMessage();
        var attempts = 0;
        using var transport = new HttpClient(new Handler((_, _) => {
            attempts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent(json) });
        }));
        var error = Assert.ThrowsAsync<HttpRequestException>(() => EmailCommon.SendCloudAsync(EmailProvider.Outlook,
            message, transport, (_, _) => Task.FromResult("test-token"), default));
        Assert.That(error.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(error.Message, Does.Contain("404").And.Contain("ResourceNotFound").And.Contain(graphCode).And.Contain(expectedGuidance));
        Assert.That(error.Message, Does.Contain(requestId).And.Not.Contain("private provider detail"));
        Assert.That(attempts, Is.EqualTo(1));
    }

    [Test]
    public void OutlookRejectionWithNonJsonBodyKeepsHttpStatusAndRequestIdHeader() {
        var requestId = Guid.NewGuid().ToString();
        using var message = new MimeMessage();
        using var transport = new HttpClient(new Handler((_, _) => {
            var response = new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("<html>private response</html>") };
            response.Headers.Add("request-id", requestId);
            return Task.FromResult(response);
        }));
        var error = Assert.ThrowsAsync<HttpRequestException>(() => EmailCommon.SendCloudAsync(EmailProvider.Outlook,
            message, transport, (_, _) => Task.FromResult("test-token"), default));
        Assert.That(error.Message, Does.Contain("HTTP 404").And.Contain(requestId).And.Not.Contain("private response"));
    }

    [Test]
    public async Task TestButtonShowsDeliveryExceptionAsAnErrorNotification() {
        config.SmtpHostName = "localhost";
        config.SmtpHostPort = 587;
        config.SmtpFromAddress = "scope@example.net";
        config.SmtpDefaultRecipients = "observer@example.net";
        var send = Substitute.For<SendToEmail>();
        send.Subject = "Test";
        send.Body = "Test";
        const string rejection = "Outlook rejected the email submission (HTTP 404, MailboxNotEnabledForRESTAPI).";
        send.Execute(default, default).Returns(Task.FromException(new HttpRequestException(rejection)));
        var successes = new List<string>();
        var errors = new List<string>();

        var sent = await GroundStationConfig.RunEmailTestAsync(send, successes.Add, errors.Add);

        Assert.That(sent, Is.False);
        Assert.That(successes, Is.Empty);
        Assert.That(errors.Single(), Does.Contain(rejection));
        await send.Received(1).Execute(default, default);
    }

    [TestCase(EmailProvider.Gmail)]
    [TestCase(EmailProvider.Outlook)]
    public async Task StartupReportsOnlyConnectionsThatNeedANewSignIn(EmailProvider provider) {
        var profile = profiles.ActiveProfile;
        profile.Name.Returns("Observatory");
        config.EmailProvider = provider;
        var account = new EmailAccount(Guid.NewGuid(), "account", "observer@example.net", "client");
        profile.PluginSettings.SetValue(PluginOptionsAccessor.GetAssemblyGuid(typeof(Plugin)).Value,
            $"EmailAccount.{provider}", JsonConvert.SerializeObject(account));
        var alerts = new List<string>();
        var checkedAccounts = new List<EmailDeliverySettings>();
        Task result = Task.CompletedTask;
        Task Refresh(EmailDeliverySettings settings, CancellationToken ct) {
            checkedAccounts.Add(settings);
            return result;
        }

        await config.CheckEmailSessionAtStartupAsync(Refresh, alerts.Add, default);
        result = Task.FromException(new HttpRequestException("offline"));
        await config.CheckEmailSessionAtStartupAsync(Refresh, alerts.Add, default);
        result = Task.FromCanceled(new CancellationToken(true));
        await config.CheckEmailSessionAtStartupAsync(Refresh, alerts.Add, default);
        Assert.That(alerts, Is.Empty);

        result = Task.FromException(new EmailReconnectRequiredException(provider));
        await config.CheckEmailSessionAtStartupAsync(Refresh, alerts.Add, default);
        Assert.That(alerts.Single(), Does.Contain(provider.ToString()).And.Contain("Observatory").And.Contain("Ground Station → Email").And.Contain("Connect"));
        Assert.That(checkedAccounts.Count, Is.EqualTo(4));
        Assert.That(checkedAccounts.All(s => s.Provider == provider && s.ProfileId == profile.Id && s.Account.CacheId == account.CacheId), Is.True);
    }

    [TestCase(EmailProvider.SMTP)]
    [TestCase(EmailProvider.Gmail)]
    [TestCase(EmailProvider.Outlook)]
    public async Task StartupSkipsProfilesWithoutASelectedOAuthConnection(EmailProvider provider) {
        config.EmailProvider = provider;
        var other = provider == EmailProvider.Gmail ? EmailProvider.Outlook : EmailProvider.Gmail;
        var account = new EmailAccount(Guid.NewGuid(), "account", "observer@example.net", "client");
        profiles.ActiveProfile.PluginSettings.SetValue(PluginOptionsAccessor.GetAssemblyGuid(typeof(Plugin)).Value,
            $"EmailAccount.{other}", JsonConvert.SerializeObject(account));
        var attempts = 0;
        await config.CheckEmailSessionAtStartupAsync((_, _) => { attempts++; return Task.CompletedTask; }, Assert.Fail, default);
        Assert.That(attempts, Is.Zero);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task StartupDiscardsAReconnectResultAfterAccountReplacementOrShutdown(bool shuttingDown) {
        config.EmailProvider = EmailProvider.Outlook;
        var profile = profiles.ActiveProfile;
        var pluginId = PluginOptionsAccessor.GetAssemblyGuid(typeof(Plugin)).Value;
        var account = new EmailAccount(Guid.NewGuid(), "account", "observer@example.net", "client");
        profile.PluginSettings.SetValue(pluginId, "EmailAccount.Outlook", JsonConvert.SerializeObject(account));
        using var stop = new CancellationTokenSource();
        var refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alerts = new List<string>();
        var check = config.CheckEmailSessionAtStartupAsync((_, _) => refresh.Task, alerts.Add, stop.Token);
        if (shuttingDown) stop.Cancel();
        else profile.PluginSettings.SetValue(pluginId, "EmailAccount.Outlook", JsonConvert.SerializeObject(account with { CacheId = Guid.NewGuid() }));
        refresh.SetException(new EmailReconnectRequiredException(EmailProvider.Outlook));
        await check.WaitAsync(Timeout);
        Assert.That(alerts, Is.Empty);
    }

    [Test]
    public void SavedInstructionAndTriggerUseTheActiveProfile() {
        config.SmtpDefaultRecipients = "observer@example.org";
        config.SmtpFromAddress = "nina@example.net";
        config.SmtpHostName = "smtp.example.net";
        config.SmtpHostPort = 587;
        var instruction = new SendToEmail { Subject = "Session", Body = "Clear" };
        using var trigger = new FailuresToEmailTrigger(null, null, null, null, null, null, null, null, null, null, null);
        Assert.That(config.EmailProvider, Is.EqualTo(EmailProvider.SMTP));
        Assert.That(instruction.Validate() && trigger.Validate(), Is.True);
        var queued = config.CaptureEmailSettings();

        var next = Substitute.For<IProfile>();
        next.PluginSettings.Returns(new PluginSettings());
        next.Id.Returns(Guid.NewGuid());
        profiles.ActiveProfile.Returns(next);
        profiles.ProfileChanged += Raise.EventWith(EventArgs.Empty);
        foreach (var provider in new[] { EmailProvider.Gmail, EmailProvider.Outlook }) {
            config.EmailProvider = provider;
            Assert.That(instruction.Validate() || trigger.Validate(), Is.False);
            Assert.That(instruction.Issues, Is.EqualTo(trigger.Issues));
            Assert.That(instruction.Issues.Single(), Does.Contain($"Reconnect {provider}"));
            var account = new EmailAccount(Guid.NewGuid(), Guid.NewGuid().ToString(), "cloud@example.org", "test-client");
            next.PluginSettings.SetValue(PluginOptionsAccessor.GetAssemblyGuid(typeof(Plugin)).Value,
                $"EmailAccount.{provider}", JsonConvert.SerializeObject(account));
            var delivery = config.CaptureEmailSettings();
            Assert.That(delivery.ProfileId, Is.EqualTo(next.Id));
            Assert.That(delivery.Provider, Is.EqualTo(provider));
            Assert.That(delivery.From, Is.EqualTo(provider == EmailProvider.Outlook ? null : account.Address));
            Assert.That(delivery.Host, Is.Null);
        }
        Assert.That(queued.Provider, Is.EqualTo(EmailProvider.SMTP));
        Assert.That(queued.Host, Is.EqualTo("smtp.example.net"));
        Assert.That(queued.From, Is.EqualTo("nina@example.net"));
        Assert.That(JsonConvert.SerializeObject(instruction), Does.Not.Contain("EmailProvider"));
    }

    [Test]
    public async Task InstructionAndQueuedFailuresUseTheirOriginalSmtpProfile() {
        using var stop = new CancellationTokenSource(Timeout);
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        config.SmtpFromAddress = "scope@example.net";
        config.SmtpDefaultRecipients = "observer@example.org";
        config.SmtpHostName = "127.0.0.1";
        config.SmtpHostPort = (ushort)((IPEndPoint)server.LocalEndpoint).Port;
        config.EmailFailureSubjectText = "Sequence failure";
        config.EmailFailureBodyText = "Check the sequence";
        var instruction = new SendToEmail { Subject = "Sequence start", Body = "Clear" };
        var first = ReceiveSmtpAsync(server, stop.Token);
        await instruction.Execute(null, stop.Token);
        using var sent = await first;
        Assert.That(sent.Subject, Is.EqualTo(instruction.Subject));
        Assert.That(sent.Headers["X-Mailer"], Does.Contain("Ground Station/"));

        var root = Substitute.For<ISequenceRootContainer>();
        Func<object, SequenceEntityFailureEventArgs, Task> failureEvent = null;
        root.When(r => r.FailureEvent += Arg.Any<Func<object, SequenceEntityFailureEventArgs, Task>>())
            .Do(call => failureEvent = call.Arg<Func<object, SequenceEntityFailureEventArgs, Task>>());
        using var trigger = new FailuresToEmailTrigger(null, null, null, null, null, null, null, null, null, null, null) { Parent = root };
        trigger.Initialize();
        trigger.SequenceBlockInitialize();
        try {
            var failure = new SequenceEntityFailureEventArgs(Substitute.For<ISequenceEntity>(), new Exception("Exposure failed"));
            await failureEvent(root, failure);
            await failureEvent(root, failure); // The first send is still waiting for the server greeting.
            var next = Substitute.For<IProfile>();
            next.PluginSettings.Returns(new PluginSettings());
            next.Id.Returns(Guid.NewGuid());
            profiles.ActiveProfile.Returns(next);
            profiles.ProfileChanged += Raise.EventWith(EventArgs.Empty);
            config.EmailProvider = EmailProvider.Gmail;
            for (int i = 0; i < 2; i++) {
                using var notification = await ReceiveSmtpAsync(server, stop.Token);
                Assert.That(notification.From.Mailboxes.Single().Address, Is.EqualTo("scope@example.net"));
                Assert.That(notification.To.Mailboxes.Single().Address, Is.EqualTo("observer@example.org"));
                Assert.That(notification.Subject, Is.EqualTo("Sequence failure"));
            }
        } finally {
            trigger.SequenceBlockTeardown();
        }
    }

    private static async Task<MimeMessage> ReceiveSmtpAsync(TcpListener server, CancellationToken ct) {
        using var client = await server.AcceptTcpClientAsync(ct);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
        await writer.WriteLineAsync("220 localhost SMTP");
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(ct) is { } line) {
            if (line == "QUIT") {
                await writer.WriteLineAsync("221 closing");
                break;
            }
            if (line == "DATA") {
                await writer.WriteLineAsync("354 send data");
                while (await reader.ReadLineAsync(ct) is { } content && content != ".")
                    data.Append(content.StartsWith("..") ? content[1..] : content).Append("\r\n");
            }
            await writer.WriteLineAsync("250 OK");
        }
        using var mime = new MemoryStream(Encoding.UTF8.GetBytes(data.ToString()));
        return MimeMessage.Load(mime);
    }

    [TestCase("""{"mail":"observer@outlook.com"}""", true, "observer@outlook.com")]
    [TestCase("""{"mail":"login@example.net","proxyAddresses":["smtp:alias@outlook.com","SMTP:primary@HOTMAIL.com"]}""", true, "primary@HOTMAIL.com")]
    [TestCase("""{"mail":"login@example.net","proxyAddresses":["smtp:observer@outlook.com"]}""", true, null)]
    [TestCase("""{"mail":"login@example.net","userPrincipalName":"observer@hotmail.com"}""", true, null)]
    [TestCase("""{"mail":"LOGIN@example.net","userPrincipalName":"login@example.net"}""", true, null)]
    [TestCase("""{"mail":"login@example.net","proxyAddresses":["SMTP:login@example.net"]}""", true, null)]
    [TestCase("""{"mail":"login@example.net"}""", false, "login@example.net")]
    [TestCase("""{}""", true, null)]
    [TestCase("""{"mail":"outlook_0123456789ABCDEF@outlook.com"}""", true, null)]
    [TestCase("""{"mail":"observer@custom.example"}""", true, null)]
    [TestCase("""{"mail":"invalid"}""", false, null)]
    [TestCase("""{"mail":"login@example.net","proxyAddresses":["smtp:alias@outlook.com","SMTP:scope@observatory.example"]}""", false, "scope@observatory.example")]
    public async Task OutlookDisplaysTheReportedPrimaryAddressWhenIdentifiable(string profileJson, bool personalAccount, string expected) {
        using var transport = new HttpClient(new Handler((request, _) => {
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Get));
            Assert.That(request.RequestUri.AbsoluteUri, Is.EqualTo("https://graph.microsoft.com/v1.0/me?$select=mail,proxyAddresses"));
            Assert.That(request.Headers.Authorization.ToString(), Is.EqualTo("Bearer test-access"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent(profileJson, Encoding.UTF8, "application/json")
            });
        }));
        var address = await OutlookMailboxProfile.GetExpectedSenderAsync(transport, "test-access", personalAccount, default);
        Assert.That(address, Is.EqualTo(expected));
    }

    [Test]
    public void OutlookKeepsLegacyConnectionsAndIgnoresTheirPreviousSender() {
        config.EmailProvider = EmailProvider.Outlook;
        var cacheId = Guid.NewGuid();
        var legacy = new { CacheId = cacheId, AccountId = "account", Address = "old-guess@outlook.com", ClientId = "client",
            SignInName = "login@example.net", FromAddress = "alias@outlook.com" };
        profiles.ActiveProfile.PluginSettings.SetValue(PluginOptionsAccessor.GetAssemblyGuid(typeof(Plugin)).Value,
            "EmailAccount.Outlook", JsonConvert.SerializeObject(legacy));
        Assert.That(config.EmailAccountStatus, Does.Contain("login@example.net"));
        Assert.That(config.OutlookExpectedSender, Is.EqualTo("Selected by Outlook at send time"));
        Assert.That(config.CaptureEmailSettings().Account.CacheId, Is.EqualTo(cacheId));
        Assert.That(config.CaptureEmailSettings().From, Is.Null);
        Assert.That(config.CaptureFailureEmailSettings().Delivery.From, Is.Null);
    }

    [Test]
    public async Task DisconnectClearsSavedOutlookMailboxBeforeCredentialCleanup() {
        var profile = profiles.ActiveProfile;
        var pluginId = PluginOptionsAccessor.GetAssemblyGuid(typeof(Plugin)).Value;
        var account = new EmailAccount(Guid.NewGuid(), "account", "login@example.net", "client", ExpectedSender: "observer@hotmail.com");
        config.EmailProvider = EmailProvider.Outlook;
        profile.PluginSettings.SetValue(pluginId, "EmailAccount.Outlook", JsonConvert.SerializeObject(account));
        Assert.That(config.ShowOutlookSender, Is.True);
        Assert.That(config.OutlookExpectedSender, Is.EqualTo("observer@hotmail.com"));
        Assert.That(config.CaptureEmailSettings().From, Is.Null);

        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EmailAccount accountToDelete = null;
        var disconnect = config.DisconnectEmailAccountAsync((_, _, oldAccount) => {
            accountToDelete = oldAccount;
            return cleanup.Task;
        });
        try {
            Assert.That(accountToDelete?.CacheId, Is.EqualTo(account.CacheId));
            Assert.That(config.HasEmailAccount, Is.False);
            Assert.That(config.ShowOutlookSender, Is.False);
            Assert.That(config.CaptureEmailSettings().From, Is.Null);
            profile.PluginSettings.TryGetValue(pluginId, "EmailAccount.Outlook", out string stored);
            Assert.That(stored, Is.Null.Or.Empty);

            var replacement = account with { CacheId = Guid.NewGuid(), ExpectedSender = "new-mailbox@outlook.com" };
            profile.PluginSettings.SetValue(pluginId, "EmailAccount.Outlook", JsonConvert.SerializeObject(replacement));
        } finally {
            cleanup.SetResult();
            await disconnect;
        }
        Assert.That(config.OutlookExpectedSender, Is.EqualTo("new-mailbox@outlook.com"));
    }

    [Test]
    public async Task OutlookRestoresTheSelectedAccountFromMsalCache() {
        var root = Directory.CreateTempSubdirectory().FullName;
        try {
            var tenant = Guid.NewGuid().ToString();
            var user = Guid.NewGuid().ToString();
            var registration = new EmailClientRegistration(Guid.NewGuid().ToString(), null);
            var account = new EmailAccount(Guid.NewGuid(), $"{user}.{tenant}", "observer@example.org", registration.ClientId);
            var cache = new EmailTokenCache(root, Guid.NewGuid(), EmailProvider.Outlook, account.CacheId);
            const string environment = "login.windows.net";
            const string scope = "https://graph.microsoft.com/Mail.Send";
            var now = DateTimeOffset.UtcNow;
            var accountKey = $"{account.AccountId}-{environment}-{tenant}";
            var accessKey = $"{account.AccountId}-{environment}-accesstoken-{registration.ClientId}-{tenant}-{scope}".ToLowerInvariant();
            var serialized = new JObject {
                ["RefreshToken"] = new JObject {
                    [$"{account.AccountId}-{environment}-refreshtoken-{registration.ClientId}--"] = JObject.FromObject(
                        new { home_account_id = account.AccountId, environment, client_id = registration.ClientId,
                            credential_type = "RefreshToken", secret = "test-refresh-token" })
                },
                ["Account"] = new JObject {
                    [accountKey] = JObject.FromObject(new { home_account_id = account.AccountId, environment, realm = tenant,
                        local_account_id = user, username = account.Address, authority_type = "MSSTS" })
                },
                ["AccessToken"] = new JObject {
                    [accessKey] = JObject.FromObject(new { home_account_id = account.AccountId, environment, realm = tenant,
                        client_id = registration.ClientId, credential_type = "AccessToken", target = scope, secret = "cached-outlook",
                        cached_at = now.ToUnixTimeSeconds().ToString(), expires_on = now.AddHours(1).ToUnixTimeSeconds().ToString() })
                }
            };
            using (await cache.LockAsync(default)) cache.Write(Encoding.UTF8.GetBytes(serialized.ToString()));
            using var stop = new CancellationTokenSource(Timeout);
            var token = await EmailAuthentication.GetAccessTokenAsync(cache, registration, EmailProvider.Outlook, account, false, stop.Token);
            Assert.That(token, Is.EqualTo("cached-outlook"));
            var other = account with { AccountId = $"{Guid.NewGuid()}.{tenant}" };
            var error = Assert.ThrowsAsync<EmailReconnectRequiredException>(async () =>
                await EmailAuthentication.GetAccessTokenAsync(cache, registration, EmailProvider.Outlook, other, false, stop.Token));
            Assert.That(error.Message, Does.Contain("Reconnect Outlook"));
        } finally {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task SilentGoogleTokenSurvivesRestartAndCacheIsIsolated() {
        var root = Directory.CreateTempSubdirectory().FullName;
        try {
            var profile = Guid.NewGuid();
            var account = new EmailAccount(Guid.NewGuid(), "google-user", "nina@example.net", "test.apps.googleusercontent.com");
            var cache = new EmailTokenCache(root, profile, EmailProvider.Gmail, account.CacheId);
            var registration = new EmailClientRegistration("test.apps.googleusercontent.com", "desktop");
            var json = JsonConvert.SerializeObject(new TokenResponse {
                IssuedUtc = DateTime.UtcNow, ExpiresInSeconds = 3600, AccessToken = "cached-access", RefreshToken = "private-refresh"
            });
            using (await cache.LockAsync(default)) {
                cache.Write(Encoding.UTF8.GetBytes(json));
                using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
                Assert.CatchAsync<OperationCanceledException>(async () => { using var second = await cache.LockAsync(stop.Token); });
            }
            var encrypted = File.ReadAllBytes(Directory.GetFiles(root, account.CacheId.ToString("N"), SearchOption.AllDirectories).Single());
            Assert.That(Encoding.UTF8.GetString(encrypted), Does.Not.Contain("private-refresh"));
            var reopened = new EmailTokenCache(root, profile, EmailProvider.Gmail, account.CacheId);
            var access = await EmailAuthentication.GetAccessTokenAsync(reopened, registration, EmailProvider.Gmail, account, false, default);
            Assert.That(access, Is.EqualTo("cached-access"));
            Assert.That(new EmailTokenCache(root, Guid.NewGuid(), EmailProvider.Gmail, account.CacheId).Exists, Is.False);
            Assert.That(new EmailTokenCache(root, profile, EmailProvider.Outlook, account.CacheId).Exists, Is.False);

            var factory = Substitute.For<Google.Apis.Http.IHttpClientFactory>();
            using var tokenClient = new Google.Apis.Http.ConfigurableHttpClient(new Google.Apis.Http.ConfigurableMessageHandler(new Handler(async (request, ct) => {
                Assert.That(await request.Content.ReadAsStringAsync(ct), Does.Contain("refresh_token=private-refresh"));
                return new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent("""{"access_token":"renewed","refresh_token":"rotated","token_type":"Bearer","expires_in":3600}""",
                        Encoding.UTF8, "application/json")
                };
            })));
            factory.CreateHttpClient(Arg.Any<Google.Apis.Http.CreateHttpClientArgs>()).Returns(tokenClient);
            using var flow = new GoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer {
                ClientSecrets = new ClientSecrets { ClientId = registration.ClientId, ClientSecret = registration.ClientSecret },
                HttpClientFactory = factory
            });
            using (await reopened.LockAsync(default)) {
                var refreshed = await EmailAuthentication.GetGoogleAccessTokenAsync(flow, reopened, account, true, default);
                Assert.That(refreshed, Is.EqualTo("renewed"));
                Assert.That(JsonConvert.DeserializeObject<TokenResponse>(Encoding.UTF8.GetString(reopened.Read())).RefreshToken, Is.EqualTo("rotated"));
            }
            Assert.That(await EmailAuthentication.GetAccessTokenAsync(cache, registration, EmailProvider.Gmail, account, false, default),
                Is.EqualTo("renewed"));
            using (await reopened.LockAsync(default)) reopened.Delete();
            Assert.ThrowsAsync<EmailReconnectRequiredException>(async () =>
                await EmailAuthentication.GetAccessTokenAsync(cache, registration, EmailProvider.Gmail, account, false, default));
        } finally {
            Directory.Delete(root, true);
        }
    }
}
