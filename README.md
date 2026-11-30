# Ground Station

Ground Station provides remote messaging instructions and triggers for use in NINA's Advanced Sequencer. This allows you to send alerts to messaging platforms and orchestrate IoT devices and services directly from Advanced Sequencer.

The provided instructions and triggers can be broken down in to two general categories:

* Instructions for sending free form messages to a variety of services
* Triggers for sending messages to services when something in the sequence experiences a failure

## Supported services

* Pushover — Simple and reliable desktop and iOS/Android push messaging. Pushover charges a one-time $5 per-device fee to support its service
* Telegram — Utilize the [Telegram bot API](https://core.telegram.org/bots/api) to send messages a Telegram channel
* Email — Send through SMTP, Gmail (including Google Workspace), or Outlook.com and Microsoft 365.
* HTTP - Send a generic HTTP GET or POST request to a URL
* IFTTT Webhooks — If This Then That. An easy to use configurable webhooks-based gateway to control a wide variety of messaging platforms and IoT devices. Taking full advantage requires an IFTTT Pro account
* MQTT — Publish free-form payloads to a topic on a MQTT broker. Failures are published to a specified topic with information packaged in a JSON object

Information about your session or any failures may be inserted into the messages by the use of tokens. These tokens are described on the **Message Token Help** tab.

## Connecting an email account

Open **Ground Station → Email** in the active NINA profile and select the provider. For Gmail or Outlook, choose **Connect** and complete sign-in in the browser on the NINA PC. Set the default recipients and choose **Send Test Message** to check delivery.

Outlook chooses the sender for every message. **Account** shows the Microsoft sign-in name. **Expected sender** shows the primary email address Microsoft reports at sign-in when Ground Station can identify it. If the address is uncertain, including when a personal account reports an external sign-in alias, the field reads **Selected by Outlook at send time**. Previously saved sender overrides are ignored. Use **Connect** to refresh the displayed address after an upgrade or an alias change. [Microsoft Graph user profile](https://learn.microsoft.com/en-us/graph/api/resources/user?view=graph-rest-1.0)

If Outlook returns `ErrorNonExistentMailbox`, open Outlook on the web in a private window with the same Microsoft account and check which inbox opens. Use **Connect** if you need to select another account. [Outlook.com sending addresses](https://support.microsoft.com/en-us/outlook/send-email-from-a-different-address-in-outlook-com)

**Send email** and **Failures to Email** use this profile setting. Existing profiles default to SMTP. Cloud credentials are encrypted for the current Windows user. After moving a profile to another PC, or if the provider requires consent again, use **Connect** there. **Disconnect** clears the account and its displayed address from the profile and removes its local credentials.

At NINA startup, Ground Station silently refreshes the connected Gmail or Outlook account in the active profile. If you need to sign in again, an error popup and an entry in the NINA log direct you to **Ground Station → Email → Connect**. If the provider is unreachable, Ground Station logs a warning and tries again the next time it needs to send email.

### Local development with Gmail or Outlook

From a PowerShell prompt in the repository root, copy [email-clients-template.json](email-clients-template.json) to `email-clients.json` beside `Ground Station.csproj`.

```powershell
Copy-Item -LiteralPath .\email-clients-template.json -Destination .\email-clients.json
```

Fill in the copy with the values from the registration steps below **before building**. If you only use one provider, remove the other provider's section from the copy. Git ignores `email-clients.json` so the shared template can keep its placeholders.

#### Gmail and Google Workspace

1. Choose or create a Google Cloud project for Ground Station and enable the Gmail API in it. [Gmail API in Google Cloud](https://console.cloud.google.com/apis/library/gmail.googleapis.com)
2. In **Google Auth Platform**, set the app name and support email under **Branding**. Choose **External** under **Audience** and add the Gmail address you will sign in with under **Test users**. [Google consent setup](https://developers.google.com/workspace/guides/configure-oauth-consent)
3. Under **Data Access → Add or remove scopes**, select the three scopes listed below. Click **Update**, then **Save**. Google groups the scopes automatically.

   | Data Access section | Scopes for Ground Station |
   | --- | --- |
   | Your non-sensitive scopes | `openid` and `https://www.googleapis.com/auth/userinfo.email` |
   | Your sensitive scopes | `https://www.googleapis.com/auth/gmail.send` |
   | Your restricted scopes | Leave empty. |

   Select `gmail.send` so Ground Station can send alerts to the configured recipients. Leave `gmail.send.self` unchecked.

4. Under **Clients → Create client**, choose **Desktop app**, name the client, and download its JSON when you create it. [Google desktop client setup](https://developers.google.com/workspace/guides/create-credentials#desktop-app)
5. In your local `email-clients.json`, set `Gmail.ClientId` to the downloaded `installed.client_id` and `Gmail.ClientSecret` to `installed.client_secret`. Copy the complete values, including the `.apps.googleusercontent.com` suffix on the client ID.

#### Outlook.com and Microsoft 365

1. In your Microsoft Entra tenant, open **App registrations → New registration**. Name the app **Ground Station** and select the audience that includes both **any organizational directory** and **personal Microsoft accounts**. Register the app. [Microsoft app registration](https://learn.microsoft.com/en-us/graph/auth-register-app-v2)
2. Under **Authentication → Add a platform → Mobile and desktop applications**, add the custom redirect URI `http://localhost`. Ground Station uses the system browser and a public desktop client. [Microsoft desktop redirects](https://learn.microsoft.com/en-us/entra/identity-platform/scenario-desktop-app-configuration)
3. Under **API permissions → Add a permission → Microsoft Graph → Delegated permissions**, ensure `User.Read` and `Mail.Send` are selected, then click **Add permissions**. Ground Station uses `User.Read` to look up the mailbox address at sign-in and `Mail.Send` to send alerts. [Microsoft Graph permissions setup](https://learn.microsoft.com/en-us/entra/identity-platform/quickstart-configure-app-access-web-apis)
4. In your local `email-clients.json`, set `Outlook.ClientId` to the **Application (client) ID** from **Overview**. This desktop registration requires only the client ID.

#### Build and test

Save `email-clients.json` and build Ground Station. The local post-build step copies the file alongside the plugin DLL in `%LOCALAPPDATA%\NINA\Plugins\3.0.0\Ground Station\`. In NINA, open **Ground Station → Email**, select the provider, and choose **Connect**. Set a default recipient and choose **Send Test Message**. If you change registration values, rebuild before connecting again. An entry in `%LOCALAPPDATA%\NINA\GroundStation\email-clients.json` takes precedence for that provider.

### Desktop client registration for release builds

The publisher registers Ground Station once with each provider. Observers sign in to their own mailboxes using the registrations included with the plugin. For public Gmail distribution, plan for Google's sensitive-scope verification. [Google verification](https://developers.google.com/identity/protocols/oauth2/production-readiness/sensitive-scope-verification)

In the GitHub repository, open **Settings → Secrets and variables → Actions → New repository secret**. For Gmail, set `GMAIL_CLIENT_ID` and `GMAIL_DESKTOP_CLIENT_SECRET` from the downloaded **Desktop app** JSON. For Outlook, set `OUTLOOK_CLIENT_ID` to the Entra Application (client) ID. [GitHub Actions secret setup](https://docs.github.com/en/actions/how-tos/write-workflows/choose-what-workflows-do/use-secrets#creating-secrets-for-a-repository)

During a tagged release build, GitHub Actions generates `email-clients.json` for the configured providers and includes it alongside the plugin DLL in the release ZIP. The values stay out of Git history. Anyone who downloads the plugin can inspect the packaged file.

## Getting help

Help for this plugin may be found in the **#plugin-discussions** channel on the NINA project [Discord chat server](https://discord.com/invite/rWRbVbw) or by filing an issue report at this plugin's [Github repository](https://github.com/daleghent/nina-plugins/issues).

* Some services charge a subscription or one-time fee to utilize them
* Most services require an Internet connection in order to function
* I do not provide in-depth technical support or training for the services themselves
* Ground Station is provided 'as is' under the terms of the [Mozilla Public License 2.0](https://github.com/daleghent/nina-plugins/blob/main/LICENSE.txt)
