'use strict';

// macOS releases: a zipped DUSMP Launcher.app with a signed manifest of its own.
//
// The Windows/Linux manifest (stable.json) is left alone: every installed launcher
// requires it to hold exactly those two artifacts, and a third would make them all
// refuse it. A Mac reads stable-macos.json instead.

const crypto = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const {spawnSync} = require('node:child_process');
const contract = require('./manifest.cjs');
const {requireThat, compareVersions, assertNoSymlinks, verifyEnvelope, signPayload, describeFile} = contract;

const APP = 'DUSMP Launcher.app';
const MAC_X64 = 0x01000007, MAC_ARM64 = 0x0100000c;

function unzipEntry(zip, entry) {
  const result = spawnSync('unzip', ['-p', zip, entry], {maxBuffer: 256 * 1024 * 1024});
  requireThat(!result.error && result.status === 0, `The archive has no ${entry}.`);
  return result.stdout;
}

// A wrong build must never be signed: check what is inside the archive, not its name.
function validateMacArchive(zip, version, arch) {
  assertNoSymlinks(zip);
  const listing = spawnSync('unzip', ['-Z', '-1', zip], {encoding: 'utf8', maxBuffer: 16 * 1024 * 1024});
  requireThat(listing.status === 0, 'The macOS archive cannot be read.');
  const names = listing.stdout.split('\n').filter(Boolean);
  requireThat(names.every(n => (n === 'LEIA-ME.txt' || n.startsWith(`${APP}/`)) && !n.includes('..') && !n.startsWith('/')), 'The archive holds paths outside the app.');
  const modes = spawnSync('unzip', ['-Z', zip], {encoding: 'utf8', maxBuffer: 16 * 1024 * 1024}).stdout.split('\n');
  requireThat(!modes.some(line => line.startsWith('l')), 'The archive holds symbolic links.');
  const executable = `${APP}/Contents/MacOS/DusmpLauncher`;
  requireThat(modes.some(line => line.includes(executable) && /^-r[w-]x/.test(line)), 'The program inside the archive is not executable.');
  const plist = unzipEntry(zip, `${APP}/Contents/Info.plist`).toString('utf8');
  const field = key => new RegExp(`<key>${key}</key>\\s*<string>([^<]*)</string>`).exec(plist)?.[1];
  requireThat(field('CFBundleShortVersionString') === version && field('CFBundleVersion') === version, 'The app inside the archive is not the version being released.');
  requireThat(field('CFBundleExecutable') === 'DusmpLauncher', 'Unexpected app executable.');
  const header = unzipEntry(zip, executable).subarray(0, 8);
  requireThat(header.readUInt32LE(0) === 0xfeedfacf && header.readUInt32LE(4) === (arch === 'x64' ? MAC_X64 : MAC_ARM64), `The program is not a ${arch} Mach-O executable.`);
  for (const need of ['Photino.Native.dylib', 'libcoreclr.dylib', 'DusmpLauncher.dll']) requireThat(names.includes(`${APP}/Contents/MacOS/${need}`), `The app is missing ${need}.`);
}

function currentMac(directory) {
  const file = path.join(directory, 'stable-macos.json');
  return fs.existsSync(file) ? verifyEnvelope(JSON.parse(fs.readFileSync(file, 'utf8'))) : null;
}

// Writes <directory>/macos/<version>/macos-<arch>/<zip>, then stable-macos.json last.
async function releaseMacos({zip, version, arch = 'x64', extra = [], minimumVersion, mandatory, notes, directory, privateKey}) {
  contract.versionParts(version);
  requireThat(path.basename(zip) === `DUSMP-Launcher-${version}-macos-${arch}.zip`, `The archive must be named DUSMP-Launcher-${version}-macos-${arch}.zip.`);
  validateMacArchive(zip, version, arch);
  for (const other of extra) {
    requireThat(other.arch !== arch, 'Each macOS architecture can only be released once.');
    requireThat(path.basename(other.zip) === `DUSMP-Launcher-${version}-macos-${other.arch}.zip`, `The archive must be named DUSMP-Launcher-${version}-macos-${other.arch}.zip.`);
    validateMacArchive(other.zip, version, other.arch);
  }
  assertNoSymlinks(directory);
  fs.mkdirSync(directory, {recursive: true});
  const current = currentMac(directory);
  requireThat(!current || compareVersions(version, current.version) > 0, 'The macOS release must increase the version. Replacements and downgrades are refused.');
  const copy = async (file, kind) => {
    const folder = path.join(directory, 'macos', version, `macos-${kind}`);
    requireThat(!fs.existsSync(folder), 'This macOS version directory already exists. It cannot be overwritten.');
    fs.mkdirSync(folder, {recursive: true});
    const destination = path.join(folder, path.basename(file));
    fs.copyFileSync(file, destination, fs.constants.COPYFILE_EXCL);
    const item = {os: 'macos', arch: kind, fileName: path.basename(file), url: `https://dusmp.online/launcher/releases/macos/${version}/macos-${kind}/${path.basename(file)}`, ...await describeFile(destination)};
    const copied = crypto.createHash('sha256').update(fs.readFileSync(destination)).digest('hex');
    requireThat(copied === item.sha256 && fs.statSync(destination).size === item.size, 'The copied archive does not match its hash.');
    return item;
  };
  const artifact = await copy(zip, arch);
  const artifacts = [artifact];
  for (const other of extra) artifacts.push(await copy(path.resolve(other.zip), other.arch));
  const payload = {schemaVersion: 1, channel: 'stable', version, minimumVersion: minimumVersion || version, mandatory: Boolean(mandatory),
    publishedAt: new Date().toISOString(), notes, artifacts};
  const envelope = signPayload(payload, privateKey);
  const temporary = path.join(directory, `.stable-macos.${process.pid}.tmp`);
  fs.writeFileSync(temporary, JSON.stringify(envelope, null, 2) + '\n', {flag: 'wx', mode: 0o644});
  fs.renameSync(temporary, path.join(directory, 'stable-macos.json'));
  return {envelope, artifact};
}

module.exports = {validateMacArchive, releaseMacos, currentMac};
