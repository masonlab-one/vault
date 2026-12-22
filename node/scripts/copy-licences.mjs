// The licence texts live at the repository root; npm packs only files inside this folder, so copy them in first.
import { copyFileSync } from 'node:fs';
import { join } from 'node:path';

for (const name of ['LICENSE-MIT', 'LICENSE-APACHE']) {
  copyFileSync(join(import.meta.dirname, '..', '..', name), join(import.meta.dirname, '..', name));
}
