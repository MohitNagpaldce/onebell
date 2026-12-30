# Connect Slack

1. Go to <https://api.slack.com/apps>, choose **Create New App**, then **From a manifest**.
2. Pick your workspace and paste this:

   ```yaml
   display_information:
     name: onebell
     description: Reads my notifications into one list
   oauth_config:
     scopes:
       user:
         - im:read
         - im:history
         - mpim:read
         - mpim:history
         - users:read
         - channels:read
         - channels:history
         - groups:read
         - groups:history
   settings:
     org_deploy_enabled: false
     socket_mode_enabled: false
   ```

   The last four lines under `user` are only for mentions in channels. Leave them out if you only
   want direct messages.
3. Choose **Install to Workspace**. Some workspaces ask an administrator to approve this.
4. Open **OAuth & Permissions** and copy the **User OAuth Token**. It starts with `xoxp-`.
5. Run this and paste the token when asked:

   ```bash
   onebell login slack --channel C0123456789
   ```

   Repeat `--channel` for each channel you want checked for mentions of you, or leave it out. The
   channel ID is at the bottom of the channel's details in Slack.

Keep the app inside your own workspace. Slack gives apps that are shared outside the Marketplace a
[much lower limit](https://docs.slack.dev/apis/web-api/rate-limits) on reading messages.
