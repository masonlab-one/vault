// Checks (or with --local, updates) the API report of every entry point: the package root, /pg and /mysql2.
import process from 'node:process';
import { execFileSync } from 'node:child_process';

const local = process.argv.includes('--local');
for (const entry of ['core', 'pg', 'mysql2']) {
  execFileSync('npx', ['api-extractor', 'run', '-c', `api-extractor.${entry}.json`, ...(local ? ['--local'] : [])], {
    stdio: 'inherit',
  });
}
