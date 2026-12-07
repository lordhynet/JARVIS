// Fails (exit 1) when any appsettings*.json under the given folder holds a secret, or when the folder has no settings or an
// unreadable/unparsable one. Used on the deploy image's /app before its public artifact is uploaded (see deploy-image.yml).
// A secret is a non-empty string under a key, token, password, secret or encryption-key field, or any entry in a "Keys" map.
'use strict';
const fs = require('fs');
const path = require('path');

const SECRET_NAME = /(ApiKey|Token|AppKey|Password|OwnerKey|PrivateKey|Secret|EncryptionKey|ActiveKeyId)$/i;

function findings(value, trail, out) {
  if (Array.isArray(value)) { value.forEach((item, i) => findings(item, [...trail, String(i)], out)); return out; }
  if (value && typeof value === 'object') {
    for (const [key, child] of Object.entries(value)) {
      const here = [...trail, key];
      if (key === 'Keys' && child && typeof child === 'object' && Object.keys(child).length > 0) out.push(here.join('.'));
      else if (SECRET_NAME.test(key) && typeof child === 'string' && child.length > 0) out.push(here.join('.'));
      else findings(child, here, out);
    }
  }
  return out;
}

function settingsFiles(dir) {
  return fs.readdirSync(dir, { withFileTypes: true }).flatMap(entry => {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) return settingsFiles(full);
    return /^appsettings.*\.json$/i.test(entry.name) ? [full] : [];
  });
}

const root = process.argv[2];
try {
  const files = settingsFiles(root);
  if (!files.some(f => path.basename(f).toLowerCase() === 'appsettings.json')) throw new Error('no appsettings.json found');
  const problems = files.flatMap(file => findings(JSON.parse(fs.readFileSync(file, 'utf8').replace(/^﻿/, '')), [], []).map(p => `${path.relative(root, file)}: ${p}`));
  if (problems.length) { console.error('Secret-like values found (names only):\n  ' + problems.join('\n  ')); process.exit(1); }
  console.log(`Checked ${files.length} settings file(s): no secrets.`);
} catch (error) {
  console.error(`Settings check failed: ${error.message}`);
  process.exit(1);
}
