import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { buildSampleRcvbp } from "../lib/rcvbp.mjs";

const dir = path.join(path.dirname(fileURLToPath(import.meta.url)), "..", "fixtures");
fs.mkdirSync(dir, { recursive: true });
const file = path.join(dir, "sample-5a-75e.rcvbp");
fs.writeFileSync(file, buildSampleRcvbp());
console.log(file);
