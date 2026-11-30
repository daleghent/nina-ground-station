using CommunityToolkit.Mvvm.Input;
using DaleGhent.NINA.GroundStation.Email;
using DaleGhent.NINA.GroundStation.Utilities;
using Newtonsoft.Json;
using NINA.Core.Utility;
using NINA.Core.Utility.Notification;
using NINA.Profile;
using NINA.Profile.Interfaces;
using System;
using System.Threading;
using System.Threading.Tasks;
using Settings = DaleGhent.NINA.GroundStation.Properties.Settings;

namespace DaleGhent.NINA.GroundStation.Config {
    public partial class GroundStationConfig {
        private static readonly Guid PluginId = PluginOptionsAccessor.GetAssemblyGuid(typeof(GroundStation)).Value;

        public EmailProvider EmailProvider {
            get => ProviderFor(profileService.ActiveProfile);
            set {
                if (value == EmailProvider) return;
                ConnectEmailAccountCommand.Cancel();
                pluginOptionsAccessor.SetValueInt32(nameof(EmailProvider), (int)value);
                RaisePropertyChanged();
                RaisePropertyChanged(nameof(ShowSmtp));
                RaisePropertyChanged(nameof(ShowEmailAccount));
                NotifyEmailAccountChanged();
            }
        }

        public bool ShowSmtp => EmailProvider == EmailProvider.SMTP;
        public bool ShowEmailAccount => EmailProvider is EmailProvider.Gmail or EmailProvider.Outlook;
        public bool ShowOutlookSender => EmailProvider == EmailProvider.Outlook && HasEmailAccount;
        public string OutlookExpectedSender => CurrentEmailAccount?.ExpectedSender ?? "Selected by Outlook at send time";
        public string EmailAccountStatus {
            get {
                var profile = profileService.ActiveProfile;
                var provider = ProviderFor(profile);
                var account = AccountFor(profile, provider);
                if (account == null) return "No account connected";
                var name = account.SignInName ?? account.Address;
                return EmailAuthentication.Cache(profile.Id, provider, account).Exists
                    ? name : $"Reconnect {name} on this PC";
            }
        }
        public bool HasEmailAccount => CurrentEmailAccount != null;
        private EmailAccount CurrentEmailAccount => AccountFor(profileService.ActiveProfile, EmailProvider);

        private static EmailProvider ProviderFor(IProfile profile) =>
            profile.PluginSettings.TryGetValue(PluginId, nameof(EmailProvider), out int provider)
                ? (EmailProvider)provider : EmailProvider.SMTP;

        private static EmailAccount AccountFor(IProfile profile, EmailProvider provider) {
            if (!profile.PluginSettings.TryGetValue(PluginId, $"EmailAccount.{provider}", out string json) ||
                    string.IsNullOrEmpty(json)) return null;
            try {
                return JsonConvert.DeserializeObject<EmailAccount>(json);
            } catch (JsonException) {
                return null;
            }
        }

        private void SetAccount(IProfile profile, EmailProvider provider, EmailAccount account) {
            profile.PluginSettings.SetValue(PluginId, $"EmailAccount.{provider}",
                account == null ? string.Empty : JsonConvert.SerializeObject(account));
            NotifyEmailAccountChanged();
        }

        private void NotifyEmailAccountChanged() {
            RaisePropertyChanged(nameof(EmailAccountStatus));
            RaisePropertyChanged(nameof(HasEmailAccount));
            RaisePropertyChanged(nameof(ShowOutlookSender));
            RaisePropertyChanged(nameof(OutlookExpectedSender));
        }

        internal async Task CheckEmailSessionAtStartupAsync(
                Func<EmailDeliverySettings, CancellationToken, Task> refresh, Action<string> showError, CancellationToken stopping) {
            var profile = profileService.ActiveProfile;
            if (ProviderFor(profile) is not (EmailProvider.Gmail or EmailProvider.Outlook)) return;
            var settings = CaptureEmailSettings(profile);
            if (settings.Account == null || stopping.IsCancellationRequested) return;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            try {
                await refresh(settings, timeout.Token).ConfigureAwait(false);
            } catch (EmailReconnectRequiredException) {
                if (stopping.IsCancellationRequested) return;
                var active = profileService.ActiveProfile;
                if (active?.Id != settings.ProfileId || ProviderFor(active) != settings.Provider ||
                        AccountFor(active, settings.Provider)?.CacheId != settings.Account.CacheId) return;

                var message = $"The {settings.Provider} connection for profile '{profile.Name}' needs a new sign-in before Ground Station can send email. " +
                              "Open Ground Station → Email and select Connect.";
                Logger.Error(message);
                showError(message);
            } catch (Exception ex) {
                if (stopping.IsCancellationRequested) return;
                var reason = ex is OperationCanceledException ? "timed out" : ex.GetType().Name;
                Logger.Warning($"Ground Station could not verify the {settings.Provider} email connection for profile '{profile.Name}' at startup ({reason}).");
            }
        }

        [RelayCommand(IncludeCancelCommand = true)]
        private async Task ConnectEmailAccount(CancellationToken cancellationToken) {
            var profile = profileService.ActiveProfile;
            var provider = ProviderFor(profile);
            if (provider is not (EmailProvider.Gmail or EmailProvider.Outlook)) return;
            var previous = AccountFor(profile, provider);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            try {
                var account = await EmailAuthentication.ConnectAsync(profile.Id, provider, timeout.Token);
                try {
                    timeout.Token.ThrowIfCancellationRequested();
                    SetAccount(profile, provider, account);
                } catch {
                    await EmailAuthentication.DisconnectAsync(profile.Id, provider, account);
                    throw;
                }
                await EmailAuthentication.DisconnectAsync(profile.Id, provider, previous);
            } catch (OperationCanceledException) {
                if (!cancellationToken.IsCancellationRequested) Notification.ShowError($"{provider} sign-in timed out.");
            } catch (Microsoft.Identity.Client.MsalException ex) {
                Notification.ShowError($"Outlook sign-in failed ({ex.ErrorCode}).");
            } catch (Google.Apis.Auth.OAuth2.Responses.TokenResponseException ex) {
                Notification.ShowError($"Google sign-in failed ({ex.Error?.Error}).");
            } catch (Exception ex) {
                Notification.ShowError($"{provider} sign-in failed: {ex.Message}");
            }
        }

        [RelayCommand]
        private Task DisconnectEmailAccount() => DisconnectEmailAccountAsync(EmailAuthentication.DisconnectAsync);

        internal async Task DisconnectEmailAccountAsync(Func<Guid, EmailProvider, EmailAccount, Task> deleteCredentials) {
            ConnectEmailAccountCommand.Cancel();
            var profile = profileService.ActiveProfile;
            var provider = ProviderFor(profile);
            var account = AccountFor(profile, provider);
            try {
                SetAccount(profile, provider, null);
            } catch (Exception ex) {
                Notification.ShowError($"Could not disconnect {provider}: {ex.Message}");
                return;
            }
            try {
                await deleteCredentials(profile.Id, provider, account);
            } catch (Exception ex) {
                Notification.ShowError($"The account was disconnected, but its cached {provider} credentials could not be removed: {ex.Message}");
            }
        }

        // Capture from one profile object. A queued send must never re-read the active profile.
        internal (EmailDeliverySettings Delivery, string Subject, string Body) CaptureFailureEmailSettings() {
            var profile = profileService.ActiveProfile;
            return (CaptureEmailSettings(profile),
                ReadEmailSetting(profile, nameof(EmailFailureSubjectText), Settings.Default.EmailFailureSubjectText),
                ReadEmailSetting(profile, nameof(EmailFailureBodyText), Settings.Default.EmailFailureBodyText));
        }

        internal EmailDeliverySettings CaptureEmailSettings() => CaptureEmailSettings(profileService.ActiveProfile);

        private static string ReadEmailSetting(IProfile profile, string key, string fallback) =>
            profile.PluginSettings.TryGetValue(PluginId, key, out string value) ? value : fallback;

        private static EmailDeliverySettings CaptureEmailSettings(IProfile profile) {
            var provider = ProviderFor(profile);
            if (provider != EmailProvider.SMTP) {
                var account = AccountFor(profile, provider);
                var from = provider == EmailProvider.Gmail ? account?.Address : null;
                return new EmailDeliverySettings { Provider = provider, ProfileId = profile.Id, Account = account, From = from };
            }
            return new EmailDeliverySettings {
                Provider = provider,
                From = ReadEmailSetting(profile, nameof(SmtpFromAddress), Settings.Default.SmtpFromAddress),
                Host = ReadEmailSetting(profile, nameof(SmtpHostName), Settings.Default.SmtpHostName),
                Port = profile.PluginSettings.TryGetValue(PluginId, nameof(SmtpHostPort), out ushort port) ? port : Settings.Default.SmtpHostPort,
                Username = Security.Decrypt(ReadEmailSetting(profile, nameof(SmtpUsername), Settings.Default.SmtpUsername)),
                Password = Security.Decrypt(ReadEmailSetting(profile, nameof(SmtpPassword), Settings.Default.SmtpPassword))
            };
        }
    }
}
