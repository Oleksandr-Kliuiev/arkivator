import { createNestablePublicClientApplication } from "@azure/msal-browser";
import { Problem, client, type Config, type Mailbox } from "./api";
import { mount, fatal } from "./panel";

export function outlook(): Mailbox {
  const mailbox = Office.context.mailbox;
  const current = () => {
    const message = mailbox.item;
    if (!message) throw new Problem("no_item");
    if (!message.itemId || typeof message.getAsFileAsync !== "function") throw new Problem("unsupported");
    return { id: message.itemId, subject: message.subject || "", sender: message.from?.displayName || message.from?.emailAddress || "" };
  };
  return {
    current,
    export(id: string) {
      const selected = mailbox.item;
      if (!selected || current().id !== id) throw new Problem("changed");
      return new Promise<string>((resolve, reject) => {
        selected.getAsFileAsync(result => {
          if (mailbox.item?.itemId !== id) return reject(new Problem("changed"));
          if (result.status !== Office.AsyncResultStatus.Succeeded) return reject(new Problem("export"));
          resolve(result.value);
        });
      });
    },
    onChange(refresh) {
      return new Promise<void>((resolve, reject) => {
        mailbox.addHandlerAsync(Office.EventType.ItemChanged, refresh, result => {
          if (result.status === Office.AsyncResultStatus.Succeeded) resolve();
          else reject(new Problem("item_event"));
        });
      });
    }
  };
}

// Outlook tells its own colours. Its theme can differ from the one Windows uses.
function followTheme() {
  const apply = (theme?: Office.OfficeTheme) => {
    const colour = /^#?([0-9a-f]{2})([0-9a-f]{2})([0-9a-f]{2})$/i.exec(theme?.bodyBackgroundColor ?? "");
    if (!colour) return;
    const [red, green, blue] = colour.slice(1).map(part => parseInt(part, 16));
    document.documentElement.dataset.theme = red * 0.299 + green * 0.587 + blue * 0.114 < 128 ? "dark" : "light";
  };
  try {
    apply(Office.context.officeTheme);
    if (Office.EventType.OfficeThemeChanged)
      Office.context.mailbox.addHandlerAsync(Office.EventType.OfficeThemeChanged,
        (event: Office.OfficeThemeChangedEventArgs) => apply(event.officeTheme), () => {});
  } catch { /* Colours only. The panel then follows Windows. */ }
}

// Tell apart what the employee can do something about and what only IT can. MSAL reports a
// code, and Entra adds an AADSTS number to its text. The rest of the text is not shown.
export function signInProblem(error: unknown, interactive: boolean): Problem {
  const { errorCode = "", name = "", message = "" } = (error ?? {}) as { errorCode?: string; name?: string; message?: string };
  const detail = /AADSTS\d{4,8}/.exec(message)?.[0] ?? (/^[\w.-]{1,60}$/.test(errorCode) ? errorCode : "");
  if (["user_canceled", "user_cancelled"].includes(errorCode)) return new Problem("sign_in_cancelled");
  if (["no_network_connectivity", "network_error", "post_request_failed", "endpoints_resolution_error", "timed_out"].includes(errorCode))
    return new Problem("sign_in_offline");
  // Asking for a token in the background normally ends here the first time.
  if (!interactive && (name === "InteractionRequiredAuthError" || ["no_account_error", "no_account_found"].includes(errorCode)))
    return new Problem("sign_in");
  return new Problem("sign_in_failed", detail);
}

async function start() {
  followTheme();
  const support = Office.context.requirements;
  if (!support.isSetSupported("Mailbox", "1.14") || !support.isSetSupported("NestedAppAuth", "1.1"))
    throw new Problem("unsupported");
  const response = await fetch("/api/config", { cache: "no-store" });
  if (!response.ok) throw new Problem("offline");
  const config: Config = await response.json();
  const msal = await createNestablePublicClientApplication({
    auth: { clientId: config.clientId, authority: "https://login.microsoftonline.com/" + config.tenantId },
    cache: { cacheLocation: "memoryStorage" }
  });
  const api = client(async (interactive) => {
    const request = {
      scopes: ["api://" + config.apiId + "/Archive.Write"],
      loginHint: Office.context.mailbox.userProfile.emailAddress
    };
    try {
      const result = interactive ? await msal.acquireTokenPopup(request) : await msal.acquireTokenSilent(request);
      if (!result.accessToken || result.tenantId !== config.tenantId) throw new Problem("forbidden");
      return "Bearer " + result.accessToken;
    } catch (e) {
      throw e instanceof Problem ? e : signInProblem(e, interactive);
    }
  });
  await mount(outlook(), api, config.maxBytes);
}

if (typeof Office === "undefined") fatal(new Problem("offline"));
else Office.onReady().then(start).catch(fatal);
