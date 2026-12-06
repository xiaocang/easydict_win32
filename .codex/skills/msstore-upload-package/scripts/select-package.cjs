const { createHash } = require('node:crypto');
const { createReadStream } = require('node:fs');
const { stat } = require('node:fs/promises');
const { resolve } = require('node:path');
const { createInterface } = require('node:readline/promises');
const { parseArgs } = require('node:util');

async function main() {
  const required = ['profile', 'url', 'title', 'file', 'sha256', 'bytes'];
  const keys = [...required, 'proxy-server', 'blob-direct'];
  const { values } = parseArgs({ options: Object.fromEntries(keys.map(key => [key, { type: 'string' }])) });
  if (required.some(key => !values[key])) {
    throw new Error('Required options: --profile --url --title --file --sha256 --bytes');
  }
  const url = new URL(values.url);
  if (url.origin !== 'https://partner.microsoft.com' || url.username || url.password) {
    throw new Error('Use the HTTPS Partner Center Packages URL.');
  }
  const blob = values['blob-direct'];
  if (blob && (!values['proxy-server'] || !/^[a-z0-9]+\.blob\.core\.windows\.net$/i.test(blob))) {
    throw new Error('Blob bypass requires an explicit proxy and one Azure Blob hostname.');
  }
  const file = resolve(values.file);
  const metadata = await stat(file);
  if (!metadata.isFile() || metadata.size !== Number(values.bytes) ||
      !/\.(?:msix|appx)(?:upload|bundle)?$/i.test(file)) {
    throw new Error('Package type or size does not match.');
  }
  const hash = createHash('sha256');
  for await (const chunk of createReadStream(file)) hash.update(chunk);
  if (hash.digest('hex') !== values.sha256.toLowerCase()) {
    throw new Error('Package SHA-256 does not match.');
  }
  const { chromium } = require('playwright-core');
  const args = [];
  if (values['proxy-server']) args.push(`--proxy-server=${values['proxy-server']}`);
  if (blob) args.push(`--proxy-bypass-list=${blob}`);
  const context = await chromium.launchPersistentContext(resolve(values.profile), {
    channel: 'msedge',
    headless: false,
    viewport: null,
    args,
  });
  const terminal = createInterface({ input: process.stdin, output: process.stdout });
  try {
    const page = context.pages()[0] ?? await context.newPage();
    const closed = new Promise(accept => context.once('close', accept));
    await page.goto(url.href, { waitUntil: 'domcontentloaded' }).catch(() => {
      console.log('Initial navigation did not complete. Inspect the browser before proceeding.');
    });
    const answer = await Promise.race([
      terminal.question('Sign in if needed, open the exact Packages URL and inspect existing rows. Type UPLOAD to select the package: '),
      closed,
    ]);
    if (answer !== 'UPLOAD') return;
    const input = page.locator('input[type="file"]:enabled');
    if (page.url() !== url.href || await page.title() !== values.title || await input.count() !== 1) {
      throw new Error('Expected the exact Packages URL and title with one enabled file input.');
    }
    await input.setInputFiles(file, { timeout: 5000 });
    console.log('Package selected. Inspect transfer, validation and Save in Edge. Leave the window open while analysis runs.');
    await closed;
  } finally {
    terminal.close();
    await context.close();
  }
}

main().catch(error => {
  console.error(error.message.split('\n', 1)[0].replace(/https?:\/\/\S+/g, '[URL]'));
  process.exitCode = 1;
});
