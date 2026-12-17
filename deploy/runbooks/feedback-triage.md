# Feedback from testing

While the app runs on a **development or test** database, everyone signed in sees a
**Feedback** button in the top bar. It opens a form (`/feedback`) for free text about the app.
On pilot and production databases the button is hidden and the app refuses to store feedback.

Each piece of feedback is a row in `mcm.feedback`. Besides the user's own words the app records
only:

| Column | What it holds |
| --- | --- |
| `submitted_at` | When it was sent (UTC). |
| `user_id`, `user_name` | The app user, and their display name at the time. |
| `page_route` | The page's route pattern, such as `/cases/{id:guid}/timeline`: never the real address, so no record ids or query strings. Empty when the form was opened directly. |
| `page_component` | The page's Razor component, such as `CaseTimelinePage`: search the code for `CaseTimelinePage.razor`. |
| `app_version` | The running build's informational version. |
| `body` | What the user wrote (at most 4000 characters). The form tells them not to include client details; it is still free text, so read it as such. |

Users see their own feedback under the form, with its status, issue link and reply.
Administrators see everyone's at **Feedback** (`/admin/feedback`).

## The triage agent's login

The agent reads and answers feedback directly in the database with its own login, `mcm_triage`,
which can read `mcm.feedback` and change only `status`, `issue_url` and `reply`. It can read
no other application data (like every login, it still sees PostgreSQL's own catalog, such as role
and database names). Create it once per test database, after the app has run its
migrations, as the server's admin role:

```sh
psql "host=<server> dbname=mcm user=<admin> sslmode=require" \
  -v triage_password='<new password>' -f deploy/db/feedback-triage.sql
```

The script refuses to run on a pilot or production database. Keep the password in the password
manager, and give the agent only a connection string with this login. On Azure, the agent's
address must also be allowed by the server's firewall.

To remove it, run `DROP OWNED BY mcm_triage;` as the admin role in **every** database the script
was run on (it removes the login's grants there), then `DROP ROLE mcm_triage;`.

## What the agent does

1. Read what is new:

   ```sql
   SELECT id, submitted_at, user_name, page_route, page_component, app_version, body
     FROM mcm.feedback
    WHERE status = 'new'
    ORDER BY submitted_at;
   ```

2. For each one, either open a GitHub issue in the app's repository, or answer it directly. An
   issue describes the problem in its own words: never copy names or other details that look
   like they are about real people.
3. Record what it did. The user sees the status, the issue link and the reply in the app:

   ```sql
   UPDATE mcm.feedback
      SET status = 'issue_opened',
          issue_url = 'https://github.com/missingchildrenmn/mcm-casemanagement/issues/123',
          reply = 'Thanks: this is a bug, and it is tracked in the linked issue.'
    WHERE id = '<id>';
   ```

Statuses: `new` (not looked at yet), `triaged` (looked at, nothing to do yet), `issue_opened`,
`answered`, `closed`. `issue_url` must be a `https://github.com/...` link. `replied_at` is set
by the database when the reply changes. What the user wrote, when and where can't be changed.
Every change is in the change log under the `mcm_triage` login, with no app user.

## Feedback that includes client details

The form warns against it, but feedback is free text. Its body is never copied into the change
log, so deleting the row removes it for good. Connect as `mcm_owner` and run
`DELETE FROM mcm.feedback WHERE id = '<id>';` (the change log records that a row was deleted,
without the text), and tell the person who sent it.
