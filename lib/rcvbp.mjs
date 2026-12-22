import zlib from "node:zlib";

const SIG_COMPRESSED = Buffer.from([
  0x20, 0x20, 0x19, 0xbe, 0x74, 0x23, 0x43, 0x45, 0xb1, 0xc7, 0x93, 0x03, 0x9b,
  0x83, 0xae, 0xab,
]);
const SIG_INLINE = Buffer.from([
  0xcb, 0x3a, 0x3f, 0x21, 0x52, 0x07, 0x3d, 0x45, 0xa8, 0xd6, 0x08, 0x43, 0x5f,
  0x7a, 0x6c, 0xd5,
]);

const RECORD_NAMES = {
  0x01: "Main receiver parameters",
  0x03: "Pixel and row mapping",
  0x07: "Gamma or calibration table",
  0x83: "RGB coefficients",
  0x84: "Driver-chip registers",
  0x86: "Switch status",
  0x89: "RGB coefficients",
  0x8a: "Secondary parameters",
  0x8d: "Void row and column table",
  0x8e: "Gamma calibration table",
  0x8f: "8-bit gamma control points",
  0x91: "Gamma calibration gray",
  0x95: "Gamma calibration delta",
  0xca: "Cabinet geometry",
  0xcd: "Cabinet identity",
  0xd8: "Calibration filler",
  0xda: "Gamma calibration delta",
};

const LINE_DIR = {
  0: "Right to left",
  1: "Left to right",
  2: "Top to bottom",
  3: "Bottom to top",
};

const CRC_TABLE = (() => {
  const table = new Uint32Array(256);
  for (let i = 0; i < 256; i += 1) {
    let c = i;
    for (let k = 0; k < 8; k += 1) {
      c = c & 1 ? (c >>> 1) ^ 0xedb88320 : c >>> 1;
    }
    table[i] = c >>> 0;
  }
  return table;
})();

/** CRC-32 used by the .rcvbp trailer: init 0, reflected poly, no final invert. */
export function trailerCrc(buf) {
  let crc = 0;
  for (let i = 0; i < buf.length; i += 1) {
    crc = CRC_TABLE[(crc ^ buf[i]) & 0xff] ^ (crc >>> 8);
  }
  return crc >>> 0;
}

function u16le(buf, off) {
  return buf.readUInt16LE(off);
}

function u32le(buf, off) {
  return buf.readUInt32LE(off);
}

function parseRecords(blob, slack) {
  const records = [];
  let off = 0;
  while (off + 4 + slack <= blob.length) {
    const size = u16le(blob, off);
    if (size < 4) {
      throw new Error(`Record at offset ${off} has an invalid size.`);
    }
    if (off + size > blob.length) {
      throw new Error(`Record at offset ${off} runs past the end of the file.`);
    }
    const marker = blob[off + 2];
    const id = blob[off + 3];
    const payload = blob.subarray(off + 4, off + size);
    records.push({
      offset: off,
      marker,
      id,
      type: (marker << 8) | id,
      size,
      payload,
      empty: payload.every((b) => b === 0),
      name: RECORD_NAMES[id] || "Undocumented record",
    });
    off += size;
  }
  if (blob.length - off > slack) {
    throw new Error("The record stream does not fill the decompressed file.");
  }
  return records;
}

function readMain(payload) {
  if (!payload || payload.length < 0x0c4) return null;
  const chipLow = payload[0x036];
  const chipHigh = payload.length > 0x204 ? payload[0x204] : 0;
  const chipId = chipLow | (chipHigh << 8);
  const lineDir = payload[0x03c];
  const outputModel = payload[0x04e];
  return {
    moduleWidth: payload[0x000],
    moduleHeightStored: payload[0x001],
    scan: payload[0x020],
    serialClock: u16le(payload, 0x021),
    grayLevel: payload[0x023],
    gamma: payload.length >= 0x020 ? payload.readFloatLE(0x01c) : null,
    colorSwap: payload[0x02b],
    colorSource: [payload[0x02c], payload[0x02d], payload[0x02e]],
    lineDir,
    lineDirLabel: LINE_DIR[lineDir] || `Code ${lineDir}`,
    chipId,
    chipIdHex: `0x${chipId.toString(16).toUpperCase().padStart(4, "0")}`,
    decodeChip: payload[0x0fb],
    maxWidth: u16le(payload, 0x0c0),
    maxHeight: u16le(payload, 0x0c2),
    current: {
      red: payload[0x032],
      green: payload[0x033],
      blue: payload[0x034],
      virtualRed: payload[0x035],
    },
    refreshHz: payload.length >= 0x0ae ? payload.readFloatLE(0x0aa) : null,
    outputModel,
    thirtyTwoGroup: Boolean(outputModel & 1),
  };
}

function warningsFor(main, records) {
  const warnings = [];
  if (!main) {
    warnings.push("This file has no main parameter record, so the panel settings cannot be shown.");
    return warnings;
  }
  if (main.scan < 1 || main.scan > 128) {
    warnings.push(`Scan 1/${main.scan} is outside the 5A-75E range of 1/1 through 1/128.`);
  }
  if (main.maxWidth > 1024) {
    warnings.push(`Control width ${main.maxWidth} is above the 5A-75E limit of 1024 pixels.`);
  }
  if (main.maxHeight > 256) {
    warnings.push(`Control height ${main.maxHeight} is above the 5A-75E PWM limit of 256 pixels.`);
  } else if (main.maxHeight > 128) {
    warnings.push(
      `Control height ${main.maxHeight} fits a PWM or ShiXin build. A normal-chip 5A-75E is limited to 128 pixels of height.`,
    );
  }
  if (!main.thirtyTwoGroup) {
    warnings.push(
      "The file is not marked for 32 data groups. A 5A-75E cabinet is normally configured for 32 groups.",
    );
  }
  const mapping = records.find((r) => r.id === 0x03);
  if (!mapping || mapping.empty) {
    warnings.push("The pixel mapping table is empty. Confirm this file was saved from a working cabinet.");
  }
  if (main.moduleWidth === 0 || main.scan === 0) {
    warnings.push("Module width or scan is zero. Do not send this file to a cabinet.");
  }
  return warnings;
}

/**
 * Parse a Colorlight .rcvbp or .rcvp parameter file.
 * Returns a summary safe to show in the UI. Raw payloads stay on the server.
 */
export function inspectRcvbp(input, filename = "parameters.rcvbp") {
  const buf = Buffer.isBuffer(input) ? input : Buffer.from(input);
  if (buf.length < 36) {
    throw new Error("This file is too small to be a Colorlight parameter file.");
  }
  if (buf.length > 2 * 1024 * 1024) {
    throw new Error("This file is larger than 2 MB.");
  }

  const signature = buf.subarray(0, 16);
  const compressed = signature.equals(SIG_COMPRESSED);
  const inline = signature.equals(SIG_INLINE);
  if (!compressed && !inline) {
    throw new Error("This file does not start with a Colorlight .rcvbp or .rcvp signature.");
  }

  const version = u32le(buf, 0x10);
  let blob;
  let crcOk = null;
  let crcStored = null;
  let crcComputed = null;

  if (compressed) {
    if (buf.length < 36) throw new Error("The compressed parameter file is truncated.");
    const compressedSize = u32le(buf, 0x14);
    const rawSize = u32le(buf, 0x18);
    if (rawSize > 4 * 1024 * 1024) {
      throw new Error("The decompressed parameter data is too large.");
    }
    const body = buf.subarray(0x20, buf.length - 4);
    if (compressedSize && body.length !== compressedSize) {
      throw new Error("The compressed size in the header does not match the file.");
    }
    try {
      blob = zlib.inflateSync(body, { maxOutputLength: 4 * 1024 * 1024 });
    } catch {
      throw new Error("The parameter data could not be decompressed.");
    }
    if (rawSize && blob.length !== rawSize) {
      throw new Error("The decompressed size in the header does not match the file.");
    }
    crcStored = buf.readUInt32LE(buf.length - 4);
    crcComputed = trailerCrc(buf.subarray(0, buf.length - 4));
    crcOk = crcStored === crcComputed;
  } else {
    blob = buf.subarray(0x14);
  }

  const records = parseRecords(blob, compressed ? 0 : 4);
  const mainRec = records.find((r) => r.id === 0x01);
  const main = readMain(mainRec?.payload);
  const warnings = warningsFor(main, records);
  if (crcOk === false) {
    warnings.unshift("The file checksum does not match. The file may be damaged.");
  }
  if (version !== 4) {
    warnings.push(`File version is ${version}. Colorlight tools normally write version 4.`);
  }

  return {
    filename,
    bytes: buf.length,
    variant: compressed ? "rcvbp" : "rcvp",
    version,
    crcOk,
    crcStored,
    crcComputed,
    recordCount: records.length,
    main,
    warnings,
    records: records.map((r) => ({
      id: `0x${r.id.toString(16).padStart(2, "0")}`,
      marker: `0x${r.marker.toString(16).padStart(2, "0")}`,
      name: r.name,
      bytes: r.payload.length,
      empty: r.empty,
    })),
  };
}

export function buildSampleRcvbp() {
  const main = Buffer.alloc(760, 0);
  main[0x000] = 64;
  main[0x001] = 32;
  main[0x020] = 16;
  main.writeUInt16LE(8, 0x021);
  main[0x023] = 14;
  main.writeFloatLE(2.8, 0x01c);
  main[0x02b] = 3;
  main[0x02c] = 2;
  main[0x02d] = 1;
  main[0x02e] = 0;
  main[0x032] = 43;
  main[0x033] = 43;
  main[0x034] = 43;
  main[0x036] = 0x6b;
  main[0x03c] = 1;
  main[0x04e] = 1;
  main.writeFloatLE(60, 0x0aa);
  main.writeUInt16LE(256, 0x0c0);
  main.writeUInt16LE(128, 0x0c2);
  main[0x204] = 0x01;

  const mapping = Buffer.alloc(3 + 16 * 3, 0);
  mapping[0] = 1;
  const secondary = Buffer.alloc(256, 0);
  secondary.writeUInt16LE(128, 0x10);
  secondary.writeUInt16LE(256, 0x12);
  const geometry = Buffer.alloc(256, 0);
  geometry.writeUInt16LE(64, 0);
  geometry.writeUInt16LE(16, 2);

  const records = [
    [0x0a, 0x01, main],
    [0x0a, 0x03, mapping],
    [0x0a, 0x8a, secondary],
    [0x0a, 0xca, geometry],
  ];
  const parts = [];
  for (const [marker, id, payload] of records) {
    const header = Buffer.alloc(4);
    header.writeUInt16LE(payload.length + 4, 0);
    header[2] = marker;
    header[3] = id;
    parts.push(header, payload);
  }
  const blob = Buffer.concat(parts);
  const compressed = zlib.deflateSync(blob, { level: 9 });
  const out = Buffer.alloc(0x20 + compressed.length + 4);
  SIG_COMPRESSED.copy(out, 0);
  out.writeUInt32LE(4, 0x10);
  out.writeUInt32LE(compressed.length, 0x14);
  out.writeUInt32LE(blob.length, 0x18);
  out.writeUInt32LE(0, 0x1c);
  compressed.copy(out, 0x20);
  out.writeUInt32LE(trailerCrc(out.subarray(0, out.length - 4)), out.length - 4);
  return out;
}
