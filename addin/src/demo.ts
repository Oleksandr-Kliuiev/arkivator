import { client, type Mailbox } from "./api";
import { mount, fatal, el } from "./panel";

const examples = [
  ["P22 1087 • Leveranse av limtre", "Kari Nilsen", "Innboks"],
  ["SV: p24-0150 • Tegninger til godkjenning", "Ola Hansen", "Sendt"],
  ["Revidert fremdriftsplan", "Ingrid Berg", "Uten nummer"],
  ["P22_1087 og P24 0150 • Samordning", "Kari Nilsen", "To prosjekter"],
  ["P26-9999 • Ny tegning", "Ingrid Berg", "Ukjent prosjekt"],
  ["P22_1087 • Kontroll av fase", "Demo", "Flytting"],
  ["P22_1087 • Tegningspakke", "Kari Nilsen", "Stort vedlegg"]
];
const select = el<HTMLSelectElement>("samples");
examples.forEach(([, , label], i) => select.add(new Option(label, String(i))));
el("sandbox").hidden = false;

const inbox: Mailbox = {
  current() {
    const [subject, sender] = examples[select.selectedIndex];
    return { id: select.value, subject, sender };
  },
  async export(id) {
    const { sender, subject } = this.current();
    const message = [
      "Message-ID: <demo-" + id + "@example.invalid>",
      "From: " + sender + " <sender@example.invalid>", "To: Demo <demo@example.invalid>",
      "Date: Tue, 24 Nov 2026 07:18:00 +0000", "Subject: " + subject, "MIME-Version: 1.0",
      "Content-Type: multipart/mixed; boundary=Demo", "", "--Demo",
      "Content-Type: text/plain; charset=UTF-8", "", "Prøvemelding. Se vedlegget.", "--Demo",
      "Content-Type: text/plain; name=leveranse.txt", "Content-Disposition: attachment; filename=leveranse.txt",
      "", "Eksempel fra ARE Arkiver.",
      ...(id === "6" ? Array<string>(90000).fill("Tegning ".repeat(9)) : []), "--Demo--", ""
    ].join("\r\n");
    let binary = "";
    const bytes = new TextEncoder().encode(message);
    for (let at = 0; at < bytes.length; at += 8192) binary += String.fromCharCode(...bytes.subarray(at, at + 8192));
    return btoa(binary);
  },
  onChange(refresh) { select.addEventListener("change", refresh); }
};
mount(inbox, client(async () => "Fixture local-only"), 26214400).catch(fatal);
