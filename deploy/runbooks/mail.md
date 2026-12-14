# Reminder emails

The app sends content-free reminder emails (TASK-3): new alerts, tasks due, certifications to
renew and, if turned on, a monthly "log your hours" reminder. Each says only what kind of thing is
waiting and links to the app; no name, case or task ever goes in an email. They go to each user's
**notice email**, set by the Administrator on the user's page. The Administrator turns each kind on
or off in **Settings**. Until a mail server is set up, nothing is sent and the app logs "reminder
emails are off" once at startup.

## Microsoft 365 (MCM's tenant)

Exchange Online is retiring password ("Basic") sign-in for SMTP, so the app signs in with OAuth as
an app registration. Done once by an Exchange administrator (Rocky or MCM's Executive Director),
following Microsoft's [Authenticate an IMAP, POP or SMTP connection using OAuth](https://learn.microsoft.com/exchange/client-developer/legacy-protocols/how-to-authenticate-an-imap-pop-smtp-application-by-using-oauth)
(check it for changes; the steps below are its client-credentials part):

1. **A mailbox to send from**, such as a shared mailbox `reminders@<MCM's domain>`. Replies aren't
   read; the emails say so.
2. **An app registration** in Entra (Microsoft Entra admin center, App registrations, New):
   name "MCM Case Manager mail", single tenant. Under API permissions add **Office 365 Exchange
   Online** (APIs my organization uses), Application permissions, **SMTP.SendAsApp**, and grant
   admin consent. Under Certificates & secrets make a client secret; note its expiry.
3. **Let it send as that mailbox**, in Exchange Online PowerShell (`Connect-ExchangeOnline`),
   using the app's Application (client) ID and the Object ID of its *Enterprise application*
   (not the app registration):

   ```powershell
   New-ServicePrincipal -AppId <application-id> -ObjectId <enterprise-app-object-id>
   Add-MailboxPermission -Identity "reminders@<domain>" -User <enterprise-app-object-id> -AccessRights FullAccess
   ```

4. **SMTP AUTH** must be on for that mailbox (Microsoft 365 admin center, the mailbox, Mail,
   Manage email apps, Authenticated SMTP).
5. In the host's `.env` (Compose) or the Helm values (Kubernetes):

   ```
   MCM_MAIL_HOST=smtp.office365.com
   MCM_MAIL_PORT=587
   MCM_MAIL_USERNAME=reminders@<domain>
   MCM_MAIL_FROM=reminders@<domain>
   MCM_MAIL_OAUTH_TENANT_ID=<directory (tenant) id>
   MCM_MAIL_OAUTH_CLIENT_ID=<application id>
   MCM_MAIL_OAUTH_CLIENT_SECRET=<the secret>
   ```

   Keep the secret in MCM's password manager, and put a reminder before it expires.
6. Restart the app, give yourself a notice email, give yourself a task due today, and check that an
   email arrives after 7 AM.

## Another provider

Any SMTP service that takes a username and password: set `MCM_MAIL_HOST`, `MCM_MAIL_PORT`,
`MCM_MAIL_SECURITY` (`StartTls` on 587, `SslOnConnect` on 465), `MCM_MAIL_USERNAME`,
`MCM_MAIL_PASSWORD` and `MCM_MAIL_FROM`, and leave the OAuth settings empty.

## When emails don't arrive

- The log says "reminder emails are off": the host or sender isn't set.
- The log says "A reminder email wasn't sent (…)": the server refused it (for Microsoft 365,
  usually the secret expired, SMTP AUTH is off for the mailbox, or the permission wasn't granted).
  That address is tried again an hour later. The log never names the address.
- The user has no notice email, or the kind is turned off in Settings.
- Nothing is sent between 9 PM and 7 AM; task reminders go out once a day from 7 AM, the hours
  reminder in the first week of the month.
- "notice email isn't a valid address" names a user ID: fix that user's notice email on their page.

## Development

The development Compose file writes each email as an `.eml` file instead of sending it. To look at
them: `docker compose -f deploy/compose/docker-compose.yml cp app:/tmp/mail ./mail`.
