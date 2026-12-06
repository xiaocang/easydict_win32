const fs = require("node:fs");
const path = require("node:path");
const { parseArgs } = require("node:util");

const origin = "https://partner.microsoft.com";
const localePattern = /^[a-z]{2,3}(?:-[a-z0-9]{2,8})+$/i;
const productPattern = /^[a-z0-9]+$/i;
const numberPattern = /^\d+$/;

function listingAddress(input) {
  const url = new URL(input);
  const route = url.pathname.match(/^\/[a-z]{2}-[a-z]{2}\/dashboard\/products\/([a-z0-9]+)\/submissions\/\d+\/listings$/i);
  const ids = url.searchParams.getAll("languageid");
  const locales = url.searchParams.getAll("languagecode");
  if (url.origin !== origin || url.username || url.password || !route ||
      ids.length !== 1 || !numberPattern.test(ids[0]) ||
      locales.length !== 1 || !localePattern.test(locales[0])) {
    throw new Error("Expected a verified Partner Center locale listing URL");
  }
  const address = new URL(url.pathname, origin);
  address.searchParams.set("languageid", ids[0]);
  address.searchParams.set("languagecode", locales[0]);
  return { address: address.href, app: route[1].toUpperCase(), id: ids[0], locale: locales[0] };
}

function cacheFile(app, locale) {
  if (!process.env.LOCALAPPDATA) throw new Error("LOCALAPPDATA is required for locale caching");
  return path.join(process.env.LOCALAPPDATA, "msstore-update-changelog", "locales",
    app.toUpperCase(), `${locale.toLowerCase()}.json`);
}

function notesValue(file, locale) {
  const sections = fs.readFileSync(file, "utf8").replace(/^\uFEFF/, "").split(/^##[ \t]+/m).slice(1);
  const matches = sections.filter((section) => section.split(/\r?\n/, 1)[0].trim().toLowerCase() === locale);
  if (matches.length !== 1) throw new Error("Expected exactly one matching locale section");
  const value = matches[0].split(/\r?\n/).slice(1).join("\n").replace(/^\n+|\n+$/g, "");
  if (!value.split("\n").every((line) => /^- \S/.test(line))) {
    throw new Error("Every feature must occupy one line starting with '- '");
  }
  return value;
}

async function main() {
  const { values: args } = parseArgs({
    options: {
      "learn-url": { type: "string" },
      url: { type: "string" },
      app: { type: "string" },
      submission: { type: "string" },
      lang: { type: "string" },
      notes: { type: "string" },
      cdp: { type: "string" },
      write: { type: "boolean" },
    },
  });
  if (args["learn-url"]) {
    if (Object.keys(args).length !== 1) throw new Error("Use --learn-url by itself");
    const { app, locale, id } = listingAddress(args["learn-url"]);
    const file = cacheFile(app, locale);
    fs.mkdirSync(path.dirname(file), { recursive: true });
    fs.writeFileSync(file, `${JSON.stringify({ id, locale })}\n`);
    console.log("Locale mapping saved locally");
    return;
  }

  const port = Number(args.cdp);
  if (!localePattern.test(args.lang || "") || !args.notes ||
      !numberPattern.test(args.cdp || "") || port < 1 || port > 65535) {
    throw new Error("Provide --lang, --notes and a loopback --cdp port");
  }
  const locale = args.lang.toLowerCase();
  let input = args.url;
  if (input && (args.app || args.submission)) throw new Error("Choose one listing address source");
  if (!input) {
    if (!productPattern.test(args.app || "") || !numberPattern.test(args.submission || "")) {
      throw new Error("Provide --url or both --app and --submission");
    }
    const cached = JSON.parse(fs.readFileSync(cacheFile(args.app, locale), "utf8"));
    if (typeof cached.id !== "string" || !numberPattern.test(cached.id) ||
        typeof cached.locale !== "string" || cached.locale.toLowerCase() !== locale) {
      throw new Error("Invalid cached locale mapping. Relearn it from the portal");
    }
    input = `${origin}/en-us/dashboard/products/${args.app.toUpperCase()}/submissions/${args.submission}/listings?` +
      new URLSearchParams({ languageid: cached.id, languagecode: cached.locale });
  }
  const target = listingAddress(input || "");
  if (target.locale.toLowerCase() !== locale) throw new Error("Listing language differs from --lang");
  const value = notesValue(args.notes, locale);
  const { chromium } = require("../../msstore-upload-package/node_modules/playwright-core");
  const browser = await chromium.connectOverCDP(`http://127.0.0.1:${port}`, { timeout: 10000 });
  try {
    const matches = browser.contexts().flatMap((context) => context.pages()).filter((page) => {
      try {
        return listingAddress(page.url()).address === target.address;
      } catch {
        return false;
      }
    });
    if (matches.length !== 1) throw new Error("Open exactly one tab for the verified locale listing");
    const page = matches[0];
    const field = page.locator("textarea#releaseNotes, textarea[name=releaseNotes]");
    if (await field.count() !== 1 || !(await field.isVisible()) ||
        listingAddress(page.url()).address !== target.address) {
      throw new Error("Expected one visible release-notes field in the verified listing");
    }
    if (args.write) await field.fill(value, { timeout: 10000 });
    if (await field.inputValue({ timeout: 10000 }) !== value) {
      throw new Error("Current field differs from the offline notes");
    }
    console.log(args.write ? "Field matches. Save manually, reopen and compare again." : "Field matches.");
  } finally {
    await browser.close();
  }
}

main().catch((error) => {
  console.error(error.message);
  process.exitCode = 1;
});
