# Runbook: sign-in providers (Microsoft, Google, Apple)

People sign in with their own Microsoft, Google or Apple account (ADM-2). The account only says
who they are; what they can do is set in the app by the Administrator. Each provider is turned
on by giving the app its settings; a provider without settings simply has no button on the
sign-in page. The registrations are made by Rocky or MCM's Executive Director, in accounts MCM
owns (plan.md section 8).

In each registration the **redirect URI** is the app's address plus the provider's path:

| Provider | Redirect URI |
|---|---|
| Microsoft | `https://<app address>/signin-microsoft` |
| Google | `https://<app address>/signin-google` |
| Apple | `https://<app address>/signin-apple` |

The app address is the public HTTPS name (Docker Compose) or the tailnet name such as
`https://mcm.<tailnet>.ts.net` (Kubernetes POC). Apple refuses addresses that aren't public.

## Settings

Give them as environment variables (Docker Compose: in `.env` and the `app` service's
`environment`; Kubernetes: `app.extraEnv` with `valueFrom.secretKeyRef` for the secrets).
Double underscores stand for the colons in the setting names.

| Setting | What |
|---|---|
| `Authentication__Microsoft__ClientId` | The Entra app registration's Application (client) ID. |
| `Authentication__Microsoft__ClientSecret` | A client secret of that registration (secret). |
| `Authentication__Google__ClientId` | The Google OAuth client ID. |
| `Authentication__Google__ClientSecret` | Its client secret (secret). |
| `Authentication__Apple__ClientId` | The Sign in with Apple Services ID (for example `org.example.cases`). |
| `Authentication__Apple__TeamId` | MCM's Apple Developer Team ID. |
| `Authentication__Apple__KeyId` | The Key ID of the Sign in with Apple key. |
| `Authentication__Apple__PrivateKey` | The key's `.p8` file contents, PEM text including the BEGIN/END lines (secret). |

## Microsoft (free)

1. In MCM's Microsoft Entra admin center: App registrations → New registration.
2. Supported account types: **Accounts in any organizational directory and personal Microsoft
   accounts** (anyone can request access; ADM-2).
3. Redirect URI: Web, `https://<app address>/signin-microsoft`.
4. Certificates & secrets → New client secret. Note its expiry date in MCM's calendar and
   [rotate](#rotating-secrets) before then.
5. Nothing else: no API permissions beyond the default `User.Read` sign-in, no app roles (roles
   come from the app's own database, ADM-8).

## Google (free)

1. In a Google Cloud project MCM owns: APIs & Services → OAuth consent screen: External,
   app name "MCM Case Manager", scopes `openid`, `email`, `profile` only. Publish it.
2. Credentials → Create OAuth client ID → Web application, authorized redirect URI
   `https://<app address>/signin-google`.

## Apple (Apple Developer Program, 99 USD a year; nonprofit fee waivers exist)

1. Certificates, Identifiers & Profiles → Identifiers → an App ID with "Sign in with Apple",
   then a **Services ID** (this is the ClientId) with Sign in with Apple configured for the
   app's domain and the return URL `https://<app address>/signin-apple`.
2. Keys → a new key with Sign in with Apple → download the `.p8` file once; note the Key ID
   and the Team ID.
3. Apple may hide a person's email address (a relay address); that's fine: people are matched
   by their account id, never by email, and the Administrator sets the notice email.

## After turning a provider on

Restart the app (Docker Compose: `docker compose up -d app`; Kubernetes: `helm upgrade`). The
sign-in page shows "Sign in with …" for each provider. Test it with a new account: it must land
on "Request access", and nothing else in the app may open.

## Rotating secrets

Microsoft client secrets expire (at most 2 years). Make a new secret, change the setting,
restart, check a sign-in, then delete the old secret. A Google client secret or an Apple key is
rotated the same way. A leaked secret is a suspected breach: rotate it at once.
