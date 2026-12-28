// jsdom lays out and draws nothing, and has no SVG geometry: svgGeometry() gives SVG elements what bpmn-js asks for
// (matrices, transform lists, empty boxes) — enough for a real modeler or viewer to import, draw and save a diagram in a
// test.
class Matrix {
  constructor(public a = 1, public b = 0, public c = 0, public d = 1, public e = 0, public f = 0) {}
  multiply(m: Matrix) {
    return new Matrix(
      this.a * m.a + this.c * m.b, this.b * m.a + this.d * m.b,
      this.a * m.c + this.c * m.d, this.b * m.c + this.d * m.d,
      this.a * m.e + this.c * m.f + this.e, this.b * m.e + this.d * m.f + this.f);
  }
  translate(x: number, y: number) { return this.multiply(new Matrix(1, 0, 0, 1, x, y)); }
  scale(s: number) { return this.multiply(new Matrix(s, 0, 0, s, 0, 0)); }
  rotate(deg: number) { const r = (deg * Math.PI) / 180; return this.multiply(new Matrix(Math.cos(r), Math.sin(r), -Math.sin(r), Math.cos(r), 0, 0)); }
  inverse() {
    const det = this.a * this.d - this.b * this.c;
    return new Matrix(this.d / det, -this.b / det, -this.c / det, this.a / det, (this.c * this.f - this.d * this.e) / det, (this.b * this.e - this.a * this.f) / det);
  }
}
class Transform {
  type = 1;
  matrix = new Matrix();
  angle = 0;
  setMatrix(m: Matrix) { this.matrix = m; }
  setTranslate(x: number, y: number) { this.matrix = new Matrix(1, 0, 0, 1, x, y); }
  setScale(x: number, y: number) { this.matrix = new Matrix(x, 0, 0, y, 0, 0); }
  setRotate(a: number, x: number, y: number) { this.matrix = new Matrix().translate(x, y).rotate(a).translate(-x, -y); }
}
class TransformList {
  items: Transform[] = [];
  get numberOfItems() { return this.items.length; }
  clear() { this.items = []; }
  initialize(t: Transform) { this.items = [t]; return t; }
  appendItem(t: Transform) { this.items.push(t); return t; }
  getItem(i: number) { return this.items[i]; }
  createSVGTransformFromMatrix(m: Matrix) { const t = new Transform(); t.setMatrix(m); return t; }
  consolidate() {
    if (!this.items.length) return null;
    const m = this.items.reduce((acc, t) => acc.multiply(t.matrix), new Matrix());
    const t = new Transform(); t.setMatrix(m); this.items = [t];
    return t;
  }
}

/** Adds the SVG geometry to jsdom's SVG elements (once). */
export function svgGeometry() {
  const proto = (window as any).SVGElement.prototype;
  if (proto.__geometry) return;
  proto.__geometry = true;
  (globalThis as any).SVGMatrix = Matrix;
  const lists = new WeakMap<object, TransformList>();
  Object.defineProperty(proto, "transform", {
    configurable: true,
    get() {
      let l = lists.get(this);
      if (!l) { l = new TransformList(); lists.set(this, l); }
      return { baseVal: l };
    },
  });
  proto.getBBox = function () { return { x: 0, y: 0, width: 0, height: 0 }; };
  proto.getCTM = function () { return new Matrix(); };
  proto.getScreenCTM = function () { return new Matrix(); };
  proto.createSVGMatrix = function () { return new Matrix(); };
  proto.createSVGTransform = function () { return new Transform(); };
  proto.createSVGTransformFromMatrix = function (m: Matrix) { const t = new Transform(); t.setMatrix(m); return t; };
  // diagram-js measures labels on a canvas, which jsdom has not: six pixels a character, one line 14 high
  (window as any).HTMLCanvasElement.prototype.getContext = function () {
    return { font: "", measureText: (text: string) => ({ width: text.length * 6, fontBoundingBoxAscent: 11, fontBoundingBoxDescent: 3 }) };
  };
  proto.createSVGPoint = function () { return { x: 0, y: 0, matrixTransform(m: Matrix) { return { x: m.a * this.x + m.c * this.y + m.e, y: m.b * this.x + m.d * this.y + m.f }; } }; };
}
