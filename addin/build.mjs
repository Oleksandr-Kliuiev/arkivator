import { build } from "esbuild";
import { readFile, mkdir, writeFile, copyFile } from "node:fs/promises";
import { deflateSync, crc32 } from "node:zlib";

// Small raster ribbon icons generated from the same archive-box glyph at each size.
function word(n) {
  const b = Buffer.alloc(4);
  b.writeUInt32BE(n);
  return b;
}
function chunk(name, value) {
  const data = Buffer.concat([Buffer.from(name),value]);
  return Buffer.concat([word(value.length), data, word(crc32(data))]);
}
function icon(size) {
  const pixels = [];
  for (let y = 0; y < size; y++) {
    pixels.push(0);
    for (let x = 0; x < size; x++) {
      const a = (x + .5) * 16 / size, b = (y + .5) * 16 / size;
      const lid = a >= 2 && a <= 14 && b >= 3 && b < 5;
      const slot = a >= 6 && a <= 10 && b >= 7 && b < 8;
      const box = a >= 3 && a <= 13 && b >= 6 && b <= 13 && !slot;
      pixels.push(...(lid || box ? [255,255,255] : [7,94,89]));
    }
  }
  const header = Buffer.concat([word(size),word(size),Buffer.from([8,2,0,0,0])]);
  return Buffer.concat([Buffer.from("89504e470d0a1a0a","hex"),chunk("IHDR",header),
    chunk("IDAT",deflateSync(Buffer.from(pixels))),chunk("IEND",Buffer.alloc(0))]);
}
const html = await readFile("src/index.html","utf8");
for (const mode of ["office","demo"]) {
  const office = mode === "office";
  const dir = office ? "../server/wwwroot" : "../demo/wwwroot";
  await mkdir(dir, { recursive: true });
  const script = office ? '<script src="https://officeapis.public.onecdn.static.microsoft/1/office.js"></script>' : "";
  const page = office ? html.replace(/<div id="sandbox".*?<\/div>/, "") : html;
  await writeFile(dir + "/index.html",page.replace("<!--OFFICE-->", script));
  for (const name of ["panel.css","help.html"]) await copyFile("src/" + name,dir + "/" + name);
  for (const size of [16,32,64,80,128]) await writeFile(dir + "/icon-" + size + ".png",icon(size));
  await build({ entryPoints: ["src/" + mode + ".ts"], bundle: true, target: "es2022",
    outfile: dir + "/app.js", minify: true, charset: "utf8", legalComments: "eof" });
}
