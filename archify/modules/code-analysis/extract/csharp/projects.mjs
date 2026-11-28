// Declared project structure from captured csproj documents. No MSBuild
// evaluation, no imports of props/targets, no NuGet: only literal
// ProjectReference entries are read, and ownership of source files is the
// nearest ancestor project directory — an approximation of SDK-style
// globbing documented in the adapter limitations.
import path from 'node:path';
import { DOMParser } from '../../vendor/deps.cjs';

const elements = (node) => Array.from(node?.childNodes || []).filter((n) => n.nodeType === 1);

function isProjectReference(node) {
  return node.localName === 'ProjectReference';
}

// A reference path is usable only when it is literal text: MSBuild property
// expansions, item functions and conditions are outside this reader.
export function literalReference(include) {
  if (!include || include.includes('$') || include.includes('%')) return null;
  const normalized = include.split('\\').join('/');
  if (normalized.includes('\0') || normalized.startsWith('/') || /^[A-Za-z]:/.test(normalized)) return null;
  return normalized;
}

export function parseProject(file, sourceText) {
  let document;
  try {
    document = new DOMParser({ onError(level, message) { if (level !== 'warning') throw new Error(message); } })
      .parseFromString(sourceText, 'text/xml');
  } catch (error) {
    return { file, error: `csproj XML could not be parsed: ${error.message}` };
  }
  const root = document.documentElement;
  if (!root || root.localName !== 'Project') return { file, error: 'not an MSBuild project document' };
  const references = [];
  for (const node of elements(root)) {
    if (node.localName !== 'ItemGroup') continue;
    for (const item of elements(node)) {
      if (!isProjectReference(item)) continue;
      const include = literalReference(item.getAttribute('Include'));
      if (include) references.push(include);
    }
  }
  return { file, references };
}

// Resolve a ProjectReference relative to the referencing project file into a
// repository-relative POSIX path, or null when it escapes the analyzed root.
export function resolveReference(projectFile, include) {
  const projectDir = path.posix.dirname(projectFile);
  const resolved = path.posix.normalize(path.posix.join(projectDir, include));
  if (resolved === '..' || resolved.startsWith('../')) return null;
  return resolved;
}

// Assign each source file to the nearest ancestor directory holding project
// files. A directory with several projects is ambiguous: the first sorted
// project owns the files, and the others are reported in scope.unknowns.
export function assignFiles(sourceFiles, projectFiles) {
  const byDirectory = new Map();
  for (const projectFile of projectFiles) {
    const dir = path.posix.dirname(projectFile);
    if (!byDirectory.has(dir)) byDirectory.set(dir, []);
    byDirectory.get(dir).push(projectFile);
  }
  for (const list of byDirectory.values()) list.sort();
  const directories = [...byDirectory.keys()].sort((a, b) => b.length - a.length);
  const ambiguous = directories.filter((dir) => byDirectory.get(dir).length > 1)
    .map((dir) => ({ directory: dir, projects: byDirectory.get(dir) }));

  const owners = new Map();
  const loose = [];
  for (const file of sourceFiles) {
    const dir = path.posix.dirname(file) === '.' ? '' : path.posix.dirname(file);
    const owner = directories.find((candidate) => dir === candidate || candidate === '.' || dir.startsWith(`${candidate}/`));
    if (owner === undefined) { loose.push(file); continue; }
    owners.set(file, byDirectory.get(owner)[0]);
  }
  return { owners, loose, ambiguous };
}
