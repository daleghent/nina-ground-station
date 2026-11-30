using Google.Apis.Auth;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using Microsoft.Identity.Client;
using Newtonsoft.Json;
using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DaleGhent.NINA.GroundStation.Email {
    internal sealed class EmailReconnectRequiredException(EmailProvider provider)
        : InvalidOperationException($"Reconnect {provider} in Ground Station → Email.") { }

    internal static class EmailAuthentication {
        private const string GmailSend = "https://www.googleapis.com/auth/gmail.send";
        private const string OutlookSend = "https://graph.microsoft.com/Mail.Send";
        private const string OutlookReadProfile = "https://graph.microsoft.com/User.Read";
        private const string MicrosoftPersonalTenant = "9188040d-6c67-4c5b-b112-36a304b66dad";

        internal static EmailTokenCache Cache(Guid profile, EmailProvider provider, EmailAccount account) =>
            new(EmailClientRegistration.LocalDirectory, profile, provider, account.CacheId);

        internal static async Task<EmailAccount> ConnectAsync(Guid profile, EmailProvider provider, CancellationToken ct) {
            var registration = EmailClientRegistration.Load(provider);
            var cacheId = Guid.NewGuid();
            var cache = new EmailTokenCache(EmailClientRegistration.LocalDirectory, profile, provider, cacheId);
            using var lease = await cache.LockAsync(ct);
            try {
                if (provider == EmailProvider.Gmail) {
                    using var flow = GoogleFlow(registration);
                    var app = new AuthorizationCodeInstalledApp(flow, new LocalServerCodeReceiver());
                    var credential = await app.AuthorizeAsync(cacheId.ToString("N"), ct);
                    var token = credential.Token;
                    if (string.IsNullOrEmpty(token.RefreshToken) || string.IsNullOrEmpty(token.IdToken) ||
                        token.Scope?.Split(' ').Contains(GmailSend) == false) {
                        throw new InvalidOperationException("Allow Gmail to send email and grant offline access, then connect again.");
                    }
                    var identity = await GoogleJsonWebSignature.ValidateAsync(token.IdToken,
                        new GoogleJsonWebSignature.ValidationSettings { Audience = [registration.ClientId] }).WaitAsync(ct);
                    if (!identity.EmailVerified || string.IsNullOrWhiteSpace(identity.Email)) {
                        throw new InvalidOperationException("Google did not return a verified mailbox address.");
                    }
                    SaveGoogleToken(cache, token);
                    return new EmailAccount(cacheId, identity.Subject, identity.Email, registration.ClientId);
                }

                var outlook = OutlookClient(registration, cache);
                var result = await outlook.AcquireTokenInteractive([OutlookSend, OutlookReadProfile])
                    .WithUseEmbeddedWebView(false).WithPrompt(Prompt.SelectAccount).ExecuteAsync(ct);
                var signInName = result.Account.Username;
                var expectedSender = await OutlookMailboxProfile.GetExpectedSenderAsync(EmailCommon.MailClient, result.AccessToken,
                    string.Equals(result.TenantId, MicrosoftPersonalTenant, StringComparison.OrdinalIgnoreCase), ct);
                return new EmailAccount(cacheId, result.Account.HomeAccountId.Identifier, signInName, registration.ClientId, ExpectedSender: expectedSender);
            } catch {
                cache.Delete();
                throw;
            }
        }

        internal static async Task<string> GetAccessTokenAsync(EmailTokenCache cache, EmailClientRegistration registration,
                EmailProvider provider, EmailAccount account, bool forceRefresh, CancellationToken ct) {
            if (account == null || registration.ClientId != account.ClientId) throw new EmailReconnectRequiredException(provider);
            using var lease = await cache.LockAsync(ct).ConfigureAwait(false);
            if (!cache.Exists) throw new EmailReconnectRequiredException(provider);
            try {
                if (provider == EmailProvider.Gmail) {
                    using var flow = GoogleFlow(registration);
                    return await GetGoogleAccessTokenAsync(flow, cache, account, forceRefresh, ct).ConfigureAwait(false);
                }

                var outlook = OutlookClient(registration, cache);
                var identity = await outlook.GetAccountAsync(account.AccountId).ConfigureAwait(false);
                if (identity == null) throw new EmailReconnectRequiredException(provider);
                var result = await outlook.AcquireTokenSilent([OutlookSend], identity)
                    .WithForceRefresh(forceRefresh).ExecuteAsync(ct).ConfigureAwait(false);
                return result.AccessToken;
            } catch (MsalUiRequiredException) {
                throw new EmailReconnectRequiredException(provider);
            } catch (TokenResponseException ex) when (ex.Error?.Error == "invalid_grant") {
                throw new EmailReconnectRequiredException(provider);
            } catch (CryptographicException) {
                throw new EmailReconnectRequiredException(provider);
            } catch (JsonException) {
                throw new EmailReconnectRequiredException(provider);
            } catch (MsalException ex) {
                throw new InvalidOperationException($"Outlook token acquisition failed ({ex.ErrorCode}).");
            } catch (TokenResponseException ex) {
                throw new InvalidOperationException($"Google token acquisition failed ({ex.Error?.Error}).");
            }
        }

        internal static async Task DisconnectAsync(Guid profile, EmailProvider provider, EmailAccount account) {
            if (account == null) return;
            var cache = Cache(profile, provider, account);
            using var lease = await cache.LockAsync(CancellationToken.None);
            cache.Delete();
        }

        private static PkceGoogleAuthorizationCodeFlow GoogleFlow(EmailClientRegistration registration) =>
            new(new GoogleAuthorizationCodeFlow.Initializer {
                ClientSecrets = new ClientSecrets { ClientId = registration.ClientId, ClientSecret = registration.ClientSecret },
                Scopes = ["openid", "email", GmailSend],
                Prompt = "consent select_account"
            });

        private static void SaveGoogleToken(EmailTokenCache cache, TokenResponse token) =>
            cache.Write(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(token)));

        internal static async Task<string> GetGoogleAccessTokenAsync(GoogleAuthorizationCodeFlow flow, EmailTokenCache cache,
                EmailAccount account, bool forceRefresh, CancellationToken ct) {
            var token = JsonConvert.DeserializeObject<TokenResponse>(Encoding.UTF8.GetString(cache.Read()));
            if (string.IsNullOrEmpty(token?.RefreshToken)) throw new EmailReconnectRequiredException(EmailProvider.Gmail);
            var credential = new UserCredential(flow, account.AccountId, token);
            if (forceRefresh || token.IsStale) {
                await credential.RefreshTokenAsync(ct).ConfigureAwait(false);
                SaveGoogleToken(cache, credential.Token);
            }
            return credential.Token.AccessToken;
        }

        private static IPublicClientApplication OutlookClient(EmailClientRegistration registration, EmailTokenCache cache) {
            var app = PublicClientApplicationBuilder.Create(registration.ClientId)
                .WithAuthority("https://login.microsoftonline.com/common")
                .WithRedirectUri("http://localhost")
                .WithLegacyCacheCompatibility(false)
                .Build();
            app.UserTokenCache.SetBeforeAccess(args => {
                if (cache.Exists) args.TokenCache.DeserializeMsalV3(cache.Read());
            });
            app.UserTokenCache.SetAfterAccess(args => {
                if (args.HasStateChanged) cache.Write(args.TokenCache.SerializeMsalV3());
            });
            return app;
        }
    }
}
