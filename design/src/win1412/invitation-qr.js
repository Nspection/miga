// QR Code Model 2, byte mode with UTF-8 ECI, error correction L.
// The invitation is encoded entirely in memory. The SVG contains only module coordinates.
(function (root) {
  'use strict';
  const ECC_PER_BLOCK = [0, 7, 10, 15, 20, 26, 18, 20, 24, 30, 18, 20, 24, 26, 30, 22];
  const BLOCKS = [0, 1, 1, 1, 1, 1, 2, 2, 2, 2, 4, 4, 4, 4, 4, 6];

  function rawModules(version) {
    let count = (16 * version + 128) * version + 64;
    if (version >= 2) {
      const align = Math.floor(version / 7) + 2;
      count -= (25 * align - 10) * align - 55;
      if (version >= 7) count -= 36;
    }
    return count;
  }
  function capacity(version) {
    return Math.floor(rawModules(version) / 8) - ECC_PER_BLOCK[version] * BLOCKS[version];
  }
  function dataWords(bytes, version) {
    const bits = [];
    function append(value, length) {
      for (let i = length - 1; i >= 0; i--) bits.push(value >>> i & 1);
    }
    append(7, 4); // ECI mode.
    append(26, 8); // UTF-8.
    append(4, 4); // Byte mode.
    append(bytes.length, version <= 9 ? 8 : 16);
    for (const byte of bytes) append(byte, 8);
    const limit = capacity(version) * 8;
    append(0, Math.min(4, limit - bits.length));
    append(0, (8 - bits.length % 8) % 8);
    const words = [];
    for (let i = 0; i < bits.length; i += 8) {
      let word = 0;
      for (let j = 0; j < 8; j++) word = word << 1 | bits[i + j];
      words.push(word);
    }
    for (let i = 0; words.length < capacity(version); i++) words.push(i % 2 ? 0x11 : 0xec);
    return words;
  }
  function multiply(a, b) {
    let out = 0;
    for (let i = 7; i >= 0; i--) {
      out <<= 1;
      if (out & 256) out ^= 0x11d;
      if (b >>> i & 1) out ^= a;
    }
    return out;
  }
  function generator(degree) {
    const coefficients = Array(degree).fill(0);
    coefficients[degree - 1] = 1;
    let power = 1;
    for (let i = 0; i < degree; i++) {
      for (let j = 0; j < degree; j++) {
        coefficients[j] = multiply(coefficients[j], power) ^ (coefficients[j + 1] || 0);
      }
      power = multiply(power, 2);
    }
    return coefficients;
  }
  function remainder(data, coefficients) {
    const state = Array(coefficients.length).fill(0);
    for (const byte of data) {
      const feedback = byte ^ state.shift();
      state.push(0);
      for (let i = 0; i < state.length; i++) state[i] ^= multiply(coefficients[i], feedback);
    }
    return state;
  }
  function interleave(data, version) {
    const count = BLOCKS[version];
    const checkWords = ECC_PER_BLOCK[version];
    const rawWords = Math.floor(rawModules(version) / 8);
    const short = count - rawWords % count;
    const shortData = Math.floor(rawWords / count) - checkWords;
    const poly = generator(checkWords);
    const blocks = [];
    let offset = 0;
    for (let i = 0; i < count; i++) {
      const length = shortData + (i >= short ? 1 : 0);
      const message = data.slice(offset, offset + length);
      blocks.push({ message, parity: remainder(message, poly) });
      offset += length;
    }
    const words = [];
    for (let i = 0; i <= shortData; i++)
      for (const block of blocks) if (i < block.message.length) words.push(block.message[i]);
    for (let i = 0; i < checkWords; i++)
      for (const block of blocks) words.push(block.parity[i]);
    return words;
  }

  function alignmentPositions(version, size) {
    if (version === 1) return [];
    const count = Math.floor(version / 7) + 2;
    const step = Math.floor((version * 4 + count * 2 + 1) / (count * 2 - 2)) * 2;
    const result = [6];
    for (let i = count - 2; i >= 0; i--) result.push(size - 7 - i * step);
    return result;
  }

  function makeSymbol(version, words) {
    const size = 17 + version * 4;
    const empty = () => Array.from({ length: size }, () => Array(size).fill(0));
    const matrix = empty();
    const reserved = empty();
    function draw(x, y, value) {
      if (x >= 0 && y >= 0 && x < size && y < size) {
        matrix[y][x] = Number(Boolean(value));
        reserved[y][x] = 1;
      }
    }
    function finder(x, y) {
      for (let j = -4; j <= 4; j++) for (let i = -4; i <= 4; i++) {
        const radius = Math.max(Math.abs(i), Math.abs(j));
        draw(x + i, y + j, radius !== 2 && radius !== 4);
      }
    }
    function alignment(x, y) {
      for (let j = -2; j <= 2; j++) for (let i = -2; i <= 2; i++)
        draw(x + i, y + j, Math.max(Math.abs(i), Math.abs(j)) !== 1);
    }
    function format(mask) {
      const value = 8 | mask; // L occupies format bits 01.
      let parity = value;
      for (let i = 0; i < 10; i++) parity = parity << 1 ^ ((parity >>> 9) * 0x537);
      const info = ((value << 10) | parity) ^ 0x5412;
      const bit = (i) => info >>> i & 1;
      for (let i = 0; i <= 5; i++) draw(8, i, bit(i));
      draw(8, 7, bit(6)); draw(8, 8, bit(7)); draw(7, 8, bit(8));
      for (let i = 9; i < 15; i++) draw(14 - i, 8, bit(i));
      for (let i = 0; i < 8; i++) draw(size - 1 - i, 8, bit(i));
      for (let i = 8; i < 15; i++) draw(8, size - 15 + i, bit(i));
      draw(8, size - 8, 1);
    }
    for (let i = 0; i < size; i++) { draw(6, i, i % 2 === 0); draw(i, 6, i % 2 === 0); }
    finder(3, 3); finder(size - 4, 3); finder(3, size - 4);
    const positions = alignmentPositions(version, size);
    for (const x of positions) for (const y of positions) {
      if ((x === 6 && (y === 6 || y === size - 7)) || (y === 6 && x === size - 7)) continue;
      alignment(x, y);
    }
    format(0);
    if (version >= 7) {
      let parity = version;
      for (let i = 0; i < 12; i++) parity = parity << 1 ^ ((parity >>> 11) * 0x1f25);
      const info = version << 12 | parity;
      for (let i = 0; i < 18; i++) {
        const a = size - 11 + i % 3;
        const b = Math.floor(i / 3);
        draw(a, b, info >>> i & 1); draw(b, a, info >>> i & 1);
      }
    }

    const cells = [];
    let bit = 0;
    for (let right = size - 1; right >= 1; right -= 2) {
      if (right === 6) right--;
      const up = ((right + 1) & 2) === 0;
      for (let row = 0; row < size; row++) for (let column = 0; column < 2; column++) {
        const x = right - column;
        const y = up ? size - 1 - row : row;
        if (!reserved[y][x]) {
          const value = bit < words.length * 8 ? words[bit >>> 3] >>> (7 - bit % 8) & 1 : 0;
          cells.push([x, y, value]);
          bit++;
        }
      }
    }
    const masks = [
      (x, y) => (x + y) % 2 === 0,
      (_x, y) => y % 2 === 0,
      (x) => x % 3 === 0,
      (x, y) => (x + y) % 3 === 0,
      (x, y) => (Math.floor(x / 3) + Math.floor(y / 2)) % 2 === 0,
      (x, y) => x * y % 2 + x * y % 3 === 0,
      (x, y) => (x * y % 2 + x * y % 3) % 2 === 0,
      (x, y) => ((x + y) % 2 + x * y % 3) % 2 === 0
    ];
    let best = null;
    let score = Infinity;
    for (let mask = 0; mask < masks.length; mask++) {
      format(mask);
      for (const [x, y, value] of cells) matrix[y][x] = value ^ Number(masks[mask](x, y));
      const penalty = maskPenalty(matrix);
      if (penalty < score) {
        score = penalty;
        best = matrix.map((row) => row.slice());
      }
    }
    return best;
  }

  function maskPenalty(matrix) {
    const size = matrix.length;
    let score = 0;
    let dark = 0;
    function linePenalty(line) {
      let run = 1;
      let sum = 0;
      for (let i = 1; i < line.length; i++) {
        if (line[i] === line[i - 1]) run++;
        else { if (run >= 5) sum += run - 2; run = 1; }
      }
      if (run >= 5) sum += run - 2;
      const pattern = '0000' + line.join('') + '0000';
      for (let i = 0; i + 11 <= pattern.length; i++) {
        const part = pattern.slice(i, i + 11);
        if (part === '10111010000' || part === '00001011101') sum += 40;
      }
      return sum;
    }
    for (let i = 0; i < size; i++) {
      score += linePenalty(matrix[i]) + linePenalty(matrix.map((row) => row[i]));
      for (let j = 0; j < size; j++) {
        const value = matrix[i][j];
        dark += value;
        if (i && j && value === matrix[i - 1][j] && value === matrix[i][j - 1] && value === matrix[i - 1][j - 1]) score += 3;
      }
    }
    return score + Math.floor(Math.abs(100 * dark / (size * size) - 50) / 5) * 10;
  }

  function svg(value) {
    if (typeof value !== 'string' || !value || value.length > 512) return '';
    const bytes = new TextEncoder().encode(value);
    if (bytes.length > 512) return '';
    const version = BLOCKS.findIndex((_, i) => i >= 1 && (i > 9 || bytes.length < 256) && 16 + (i > 9 ? 16 : 8) + 8 * bytes.length <= 8 * capacity(i));
    if (version < 1) return '';
    const matrix = makeSymbol(version, interleave(dataWords(bytes, version), version));
    const size = matrix.length + 8;
    const commands = [];
    for (let row = 0; row < matrix.length; row++) {
      for (let column = 0; column < matrix.length;) {
        if (!matrix[row][column]) { column++; continue; }
        const start = column;
        while (matrix[row][column]) column++;
        commands.push('M' + (start + 4) + ' ' + (row + 4) + 'h' + (column - start) + 'v1H' + (start + 4) + 'z');
      }
    }
    return '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ' + size + ' ' + size + '" width="168" height="168" role="img" aria-label="QR приглашения" shape-rendering="crispEdges"><rect width="' + size + '" height="' + size + '" fill="#fff"/><path d="' + commands.join('') + '" fill="#000"/></svg>';
  }
  const M = root.MigaDesign = root.MigaDesign || {};
  M.invitationQR = { svg };
})(globalThis);
