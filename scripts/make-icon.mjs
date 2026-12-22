// Renders assets/printly.svg into assets/printly.png (256 px), a multi-size assets/printly.ico and the
// phones' Home Screen icon, Printly.Core/Web/icon.png (192 px, also used by the website) and icon-512.png.
// Needs Node.js and Playwright with Chromium: `npm i -g playwright && npx playwright install chromium`,
// then `node scripts/make-icon.mjs`.
import { chromium } from 'playwright';
import { readFileSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

const assets = path.join(path.dirname(fileURLToPath(import.meta.url)), '..', 'assets');
const svg = readFileSync(path.join(assets, 'printly.svg'), 'utf8');
// 16 and 24 px use a simplified mark so the tray icon stays legible.
const smallSvg = readFileSync(path.join(assets, 'printly-small.svg'), 'utf8');
const sizes = [16, 24, 32, 48, 64, 128, 256];

const browser = await chromium.launch();
const frames = [];
for (const size of sizes) {
  const page = await browser.newPage({ viewport: { width: size, height: size } });
  await page.setContent(`<html><body style="margin:0;background:transparent">${(size <= 24 ? smallSvg : svg).replace('<svg ', `<svg width="${size}" height="${size}" `)}</body></html>`);
  frames.push({ size, png: await page.screenshot({ omitBackground: true }) });
  await page.close();
}
// Phones cut Home Screen icons to their own shape, so this one fills the whole square.
async function phoneIcon(size) {
  const page = await browser.newPage({ viewport: { width: size, height: size } });
  await page.setContent(`<html><body style="margin:0">${svg.replace('<svg ', `<svg width="${size}" height="${size}" style="display:block" `).replace(' rx="116"', '')}</body></html>`);
  return page.screenshot();
}
const small = await phoneIcon(192), large = await phoneIcon(512);
await browser.close();

writeFileSync(path.join(assets, 'printly.png'), frames.at(-1).png);
for (const file of ['../Printly.Core/Web/icon.png', '../site/icon.png']) writeFileSync(path.join(assets, file), small);
writeFileSync(path.join(assets, '../Printly.Core/Web/icon-512.png'), large);
// ICO container with PNG-compressed frames (supported since Windows Vista).
const header = Buffer.alloc(6 + 16 * frames.length);
header.writeUInt16LE(0, 0); header.writeUInt16LE(1, 2); header.writeUInt16LE(frames.length, 4);
let offset = header.length;
frames.forEach((f, i) => {
  const e = 6 + 16 * i;
  header.writeUInt8(f.size === 256 ? 0 : f.size, e); header.writeUInt8(f.size === 256 ? 0 : f.size, e + 1);
  header.writeUInt16LE(1, e + 4); header.writeUInt16LE(32, e + 6);
  header.writeUInt32LE(f.png.length, e + 8); header.writeUInt32LE(offset, e + 12);
  offset += f.png.length;
});
writeFileSync(path.join(assets, 'printly.ico'), Buffer.concat([header, ...frames.map(f => f.png)]));
console.log(`Wrote printly.png and printly.ico (${sizes.join(', ')} px)`);
