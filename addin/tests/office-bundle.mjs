import { readFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { build } from "esbuild";

export const html = await readFile(new URL("../../server/wwwroot/index.html",import.meta.url),"utf8");
const result = await build({
  entryPoints: [fileURLToPath(new URL("../src/office.ts",import.meta.url))], bundle: true, write: false, format: "iife",
  plugins: [{
    name: "isolated-entra",
    setup(builder) {
      builder.onResolve({filter:/^@azure\/msal-browser$/}, () => ({path:"test",namespace:"stub"}));
      builder.onLoad({filter:/.*/,namespace:"stub"}, () => ({
        contents: "export const createNestablePublicClientApplication = window.identity;"
      }));
    }
  }]
});
export const script = result.outputFiles[0].text;
