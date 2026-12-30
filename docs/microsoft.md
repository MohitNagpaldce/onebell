# Connect Outlook, Teams and SharePoint

One sign-in covers all three.

1. Go to <https://entra.microsoft.com/> and open **App registrations**, then **New registration**.
2. Name it `onebell`. Under supported account types, choose your own organisation only. For a
   personal Outlook.com address, choose the option that includes personal Microsoft accounts.
3. Copy the **Application (client) ID** and the **Directory (tenant) ID**.
4. Under **Authentication**, set **Allow public client flows** to **Yes**.
5. Under **API permissions**, add these Microsoft Graph **delegated** permissions:

   | For | Permission |
   |---|---|
   | All | `User.Read` |
   | Outlook | `Mail.Read` |
   | Teams | `Chat.Read` |
   | SharePoint | `Files.Read.All` |

6. Run this, then enter the code it shows at the Microsoft page:

   ```bash
   onebell login microsoft --client-id YOUR_CLIENT_ID --tenant YOUR_TENANT_ID
   ```

Options:

- `--services outlook,teams` connects only those services. A personal Microsoft account supports
  only `outlook`, and needs `--tenant consumers`.
- `--site https://contoso.sharepoint.com/sites/team` limits SharePoint to that site. Repeat it for
  more sites. Without it, you see changes to every file you can open, which can be a lot.

Things to know:

- Microsoft does not require administrator approval for [these permissions](https://learn.microsoft.com/en-us/graph/permissions-reference),
  but your company can require it anyway, or can block sign-in by code. Ask your IT team if the
  sign-in page refuses.
- SharePoint results come from Microsoft Search, so a new change can take a while to appear.
