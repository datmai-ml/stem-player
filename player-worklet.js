// Mixes all stems first, then changes the speed of that single mix, so the stems
// can never drift apart. Speed changes keep the pitch (WSOLA: short overlapping
// slices, each nudged to line up with the waveform that came before it).
const HOP = 1280;          // samples per slice, about 29 ms
const SEARCH = 700;        // how far a slice may be nudged
const FADE = 1 / 256;      // play/pause fade per sample, avoids clicks

class StemPlayer extends AudioWorkletProcessor {
  constructor() {
    super();
    this.outL = new Float32Array(HOP);
    this.outR = new Float32Array(HOP);
    this.a = [new Float32Array(HOP), new Float32Array(HOP)];
    this.b = [new Float32Array(HOP), new Float32Array(HOP)];
    this.want = new Float32Array(HOP);
    this.area = new Float32Array(HOP + 2 * SEARCH);
    this.reset();
    this.port.onmessage = ({ data }) => this.receive(data);
  }

  reset() {
    this.sides = [];       // Int16Array each: left and right of stem 1, then of stem 2, ...
    this.gains = [];       // where the volume of each side is now
    this.targets = [];     // where each volume is heading
    this.length = 0;
    this.rate = this.rate || 1;
    this.loop = null;
    this.playing = false;
    this.level = 0;
    this.moveTo(0);
  }

  moveTo(sample) {
    this.pos = sample;     // where the song should be
    this.last = sample - HOP; // where the last slice was really taken from
    this.jump = true;
    if (this.level === 0) this.read = HOP;
  }

  receive(m) {
    if (m.type === 'reset') this.reset();
    else if (m.type === 'stem') {
      this.sides.push(m.l, m.r);
      this.gains.push(...m.gains);
      this.targets.push(...m.gains);
      this.length = Math.max(this.length, m.l.length);
    } else if (m.type === 'gains') this.targets = m.gains;
    else if (m.type === 'rate') this.rate = m.rate;
    else if (m.type === 'loop') this.loop = m.loop;
    else if (m.type === 'play') this.playing = this.sides.length > 0;
    else if (m.type === 'pause') this.playing = false;
    else if (m.type === 'seek') {
      const from = this.last;
      this.moveTo(Math.max(0, Math.min(this.length - 1, Math.round(m.sample))));
      if (this.level > 0) this.last = from; // crossfade out of the old spot
      this.report();
    }
  }

  mix(start, [L, R]) {
    L.fill(0); R.fill(0);
    for (let s = 0; s < this.sides.length; s++) {
      let g = this.gains[s] / 32768;
      const step = (this.targets[s] / 32768 - g) / HOP;
      if (g === 0 && step === 0) continue;
      const side = this.sides[s], out = s % 2 ? R : L;
      for (let i = 0, p = start; i < HOP; i++, p++, g += step) {
        if (p >= 0 && p < side.length) out[i] += side[p] * g;
      }
    }
  }

  mono(start, out) {
    out.fill(0);
    for (let s = 0; s < this.sides.length; s++) {
      const g = this.targets[s];
      if (g === 0) continue;
      const side = this.sides[s];
      for (let i = 0, p = start; i < out.length; i++, p++) {
        if (p >= 0 && p < side.length) out[i] += side[p] * g;
      }
    }
  }

  // Finds the slice near `ideal` that best continues the waveform at `next`.
  align(ideal, next) {
    this.mono(next, this.want);
    this.mono(ideal - SEARCH, this.area);
    const { want, area } = this;
    const score = (offset, stride) => {
      let dot = 0, energy = 1e-9;
      for (let i = 0; i < HOP; i += stride) {
        const v = area[offset + i];
        dot += v * want[i];
        energy += v * v;
      }
      return dot / Math.sqrt(energy);
    };
    let best = SEARCH, top = score(SEARCH, 4);
    for (let o = 0; o <= 2 * SEARCH; o += 4) {
      const v = score(o, 4);
      if (v > top) { top = v; best = o; }
    }
    const centre = best;
    top = -Infinity;
    for (let o = Math.max(0, centre - 3); o <= Math.min(2 * SEARCH, centre + 3); o++) {
      const v = score(o, 2);
      if (v > top) { top = v; best = o; }
    }
    return ideal - SEARCH + best;
  }

  nextSlice() {
    if (this.loop && this.pos >= this.loop.end) {
      const over = this.pos - this.loop.end;
      this.pos = this.loop.start + (over < 2 * HOP ? over : 0);
      this.jump = true;
    }
    if (this.pos >= this.length) {
      this.playing = false;
      this.level = 0;
      this.moveTo(0);
      this.port.postMessage({ type: 'ended' });
      return false;
    }
    const next = this.last + HOP;
    let from;
    if (this.jump) from = Math.round(this.pos);
    else if (this.rate === 1) { from = next; this.pos = next; } // untouched audio
    else from = this.align(Math.round(this.pos), next);
    this.jump = false;

    this.mix(next, this.a);
    this.mix(from, this.b);
    for (let i = 0; i < HOP; i++) {
      const w = 0.5 - 0.5 * Math.cos(Math.PI * (i + 0.5) / HOP);
      this.outL[i] = this.a[0][i] * (1 - w) + this.b[0][i] * w;
      this.outR[i] = this.a[1][i] * (1 - w) + this.b[1][i] * w;
    }
    for (let s = 0; s < this.gains.length; s++) this.gains[s] = this.targets[s];
    this.last = from;
    this.pos += HOP * this.rate;
    this.read = 0;
    this.report();
    return true;
  }

  report() {
    this.port.postMessage({ type: 'pos', sample: Math.min(this.pos, this.length) });
  }

  process(_, [output]) {
    const L = output[0], R = output[1] || output[0];
    for (let i = 0; i < L.length; i++) {
      if (!this.playing && this.level === 0) break; // rest stays silent
      if (this.read >= HOP && !this.nextSlice()) break;
      this.level = this.playing ? Math.min(1, this.level + FADE) : Math.max(0, this.level - FADE);
      L[i] = this.outL[this.read] * this.level;
      R[i] = this.outR[this.read] * this.level;
      this.read++;
    }
    return true;
  }
}

registerProcessor('stem-player', StemPlayer);
