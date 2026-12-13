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

async function start() {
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
      if (e instanceof Problem) throw e;
      throw new Problem("sign_in");
    }
  });
  await mount(outlook(), api, config.maxBytes);
}

if (typeof Office === "undefined") fatal(new Problem("offline"));
else Office.onReady().then(start).catch(fatal);
