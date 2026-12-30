# Connect Gmail

1. Create a project at <https://console.cloud.google.com/>.
2. Under **APIs & Services**, enable the **Gmail API**.
3. Set up the **OAuth consent screen**. Choose **Internal** if you have Google Workspace and only
   need your own organisation. Otherwise choose **External** and add your address as a test user.
4. Under **Credentials**, create an **OAuth client ID** of type **Desktop app**.
5. Run this, paste the client secret when asked, and finish in the browser:

   ```bash
   onebell login google --client-id YOUR_CLIENT_ID
   ```

Things to know:

- While an External app is in **Testing**, Google ends the sign-in after seven days and you need to
  run the command again.
- onebell asks for `gmail.readonly`, which Google treats as a restricted permission. Personal use
  is [exempt from Google's review](https://developers.google.com/identity/protocols/oauth2/production-readiness/restricted-scope-verification).
  If you offer an app built on onebell to the public, you need that review.
- The browser must be on the same computer as onebell.
