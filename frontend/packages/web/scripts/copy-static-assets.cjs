const fs = require('node:fs');
const path = require('node:path');

const packageRoot = path.resolve(__dirname, '..');
const sourceRoot = path.join(packageRoot, 'src');
const outputRoot = path.join(packageRoot, 'dist');
const supportedExtensions = new Set(['.css', '.svg', '.png', '.jpg', '.jpeg', '.webp', '.woff', '.woff2']);

function copyAssets(directory) {
  for (const entry of fs.readdirSync(directory, { withFileTypes: true })) {
    const sourcePath = path.join(directory, entry.name);
    if (entry.isDirectory()) {
      copyAssets(sourcePath);
      continue;
    }
    if (!supportedExtensions.has(path.extname(entry.name).toLowerCase())) continue;

    const relativePath = path.relative(sourceRoot, sourcePath);
    const outputPath = path.resolve(outputRoot, relativePath);
    const outputRelative = path.relative(outputRoot, outputPath);
    if (outputRelative.startsWith(`..${path.sep}`) || outputRelative === '..' || path.isAbsolute(outputRelative)) {
      throw new Error(`Asset path escapes package output: ${relativePath}`);
    }
    fs.mkdirSync(path.dirname(outputPath), { recursive: true });
    fs.copyFileSync(sourcePath, outputPath);
  }
}

copyAssets(sourceRoot);
const repositoryLicense = path.resolve(packageRoot, '..', '..', '..', 'LICENSE');
if (!fs.existsSync(repositoryLicense)) throw new Error(`Missing repository license: ${repositoryLicense}`);
fs.copyFileSync(repositoryLicense, path.join(packageRoot, 'LICENSE'));
const repositoryNotice = path.resolve(packageRoot, '..', '..', '..', 'NOTICE');
if (!fs.existsSync(repositoryNotice)) throw new Error(`Missing repository notice: ${repositoryNotice}`);
fs.copyFileSync(repositoryNotice, path.join(packageRoot, 'NOTICE'));
console.error(`Copied CSS and image assets from ${sourceRoot} to ${outputRoot}.`);
