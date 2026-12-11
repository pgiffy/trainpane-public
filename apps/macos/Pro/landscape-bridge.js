// Injected into the vendored shan-shui-inf page (vendor/shan-shui-inf) once it has loaded.
// Turns the generator into a scene driven by the app: hides the page's own controls,
// scrolls the scenery by distance travelled, and draws an ink runner or rider standing
// still while the hills pass. The app calls `trainpaneLandscape.update(...)` twice a second.
//
// The scenery is split by depth into layers that scroll at different speeds (parallax),
// far hills slowest and paler, with a band of grass and stones in front moving fastest.
// Each layer is a strip of tiles, one per 512-unit chunk, slid as a whole with a CSS
// transform. The scenery is generated and drawn in a Web Worker, off the page's own thread:
// the worker runs the page's generator scripts, turns each tile's SVG into a bitmap and
// hands it over, so the page only places finished pictures and its frames never wait on a
// mountain being drawn. Without OffscreenCanvas (macOS before 13.3) the worker sends the
// SVG instead and the page adds it as markup.
(function () {
  "use strict";

  // The original page shows its scenery 800 / 1.142 units tall; keeping that height keeps
  // its composition.
  var VIEW_H = 700;
  var CWID = 512;
  // Scenery units per metre travelled. A run is slower, so its camera sits closer: a 3 m/s
  // run crosses a wide panel in about forty seconds, a 9 m/s ride in about sixteen.
  var UNITS_PER_METER = { run: 14, ride: 11, none: 11 };
  // Depth bands by the generator's own y (larger is nearer the viewer). Far hills move a
  // quarter as fast as the ground and fade into the paper.
  // Each tile also covers `spill` units left and right of its chunk, for what the generator
  // draws past a piece's x: distant ranges run up to 1500 to the right, mountains about 300
  // either side, flat hills about 500.
  var LAYERS = [
    { factor: 0.25, opacity: 0.55, from: -Infinity, to: 360, spill: [350, 1550] },
    { factor: 0.55, opacity: 0.8, from: 360, to: 560, spill: [550, 550] },
    { factor: 1, opacity: 1, from: 560, to: Infinity, spill: [550, 550] },
  ];
  // The grass and stones in front of the figure.
  var FOREGROUND_FACTOR = 1.7;
  // Generated scenery reaches this many chunks past the right edge of each layer.
  var LOOKAHEAD_CHUNKS = 2;
  // Bitmap pixels per scenery unit at most, which bounds the memory a big panel's tiles take.
  var MAX_TILE_PX = 1.2;
  var INK = "rgba(28,24,20,0.86)";
  var SVG_NS = "http://www.w3.org/2000/svg";

  ["SETTING", "SOURCE_BTN"].forEach(function (id) {
    var el = document.getElementById(id);
    if (el) el.style.display = "none";
  });
  var bg = document.getElementById("BG");
  var table = bg.closest("table");
  document.body.appendChild(bg);
  if (table) table.style.display = "none";
  document.documentElement.style.overflow = "hidden";
  document.body.style.overflow = "hidden";
  bg.setAttribute("style", bg.getAttribute("style").replace(/width:[^;]*;?/, "") +
    ";position:fixed;left:0;top:0;width:100%;height:100%;overflow:hidden;");
  bg.innerHTML = "";
  // The page generated a first scene on load; the layers make their own.
  MEM.chunks = [];
  MEM.canv = "";

  var overlay = document.createElementNS(SVG_NS, "svg");
  overlay.setAttribute("style", "position:fixed;left:0;top:0;width:100%;height:100%;pointer-events:none;");
  document.body.appendChild(overlay);

  // MARK: Time of day

  // The paper follows the computer's clock: a wash multiplied over everything, warm at
  // dawn and dusk, blue at night. A red ink sun crosses the sky by day, behind the hills;
  // a pale moon shows at night, above the wash.
  var sun = document.createElement("div");
  sun.setAttribute("style", "position:absolute;border-radius:50%;pointer-events:none;background:rgba(186,58,38,0.5);" +
    "box-shadow:0 0 18px rgba(186,58,38,0.25);display:none;");
  bg.insertBefore(sun, bg.firstChild);
  var tint = document.createElement("div");
  tint.setAttribute("style", "position:fixed;left:0;top:0;width:100%;height:100%;pointer-events:none;mix-blend-mode:multiply;");
  document.body.appendChild(tint);
  var moon = document.createElement("div");
  moon.setAttribute("style", "position:fixed;border-radius:50%;pointer-events:none;background:rgba(240,234,214,0.88);" +
    "box-shadow:0 0 22px rgba(240,234,214,0.35);display:none;");
  document.body.appendChild(moon);

  // Hour → wash colour (multiplied, so white leaves the paper as it is).
  var WASH = [
    [0, [86, 99, 154]], [5, [86, 99, 154]], [6, [201, 168, 184]], [7, [244, 220, 192]], [9, [255, 255, 255]],
    [16.5, [255, 255, 255]], [18, [246, 200, 144]], [19.2, [181, 138, 160]], [20.5, [86, 99, 154]], [24, [86, 99, 154]],
  ];
  var SUNRISE = 6, SUNSET = 19.5;

  function wash(hour) {
    for (var i = 1; i < WASH.length; i++) {
      if (hour <= WASH[i][0]) {
        var a = WASH[i - 1], b = WASH[i];
        var f = (hour - a[0]) / (b[0] - a[0]);
        return a[1].map(function (v, k) { return Math.round(v + (b[1][k] - v) * f); });
      }
    }
    return WASH[WASH.length - 1][1];
  }

  // Places a disc on an arc across the sky: `f` 0…1 from rising (left) to setting (right).
  function arc(el, f, diameter) {
    var sz = size();
    el.style.width = el.style.height = diameter + "px";
    el.style.left = (0.08 + f * 0.84) * sz.w - diameter / 2 + "px";
    el.style.top = (0.34 - Math.sin(Math.PI * f) * 0.24) * sz.h - diameter / 2 + "px";
  }

  // `?hour=21` pins the time of day, for previewing the wash.
  var pinnedHour = parseFloat(new URLSearchParams(location.search).get("hour"));

  function timeOfDay() {
    var now = new Date();
    var hour = isFinite(pinnedHour) ? pinnedHour : now.getHours() + now.getMinutes() / 60;
    var c = wash(hour);
    tint.style.background = "rgb(" + c[0] + "," + c[1] + "," + c[2] + ")";
    var d = size().h * 0.09;
    if (hour >= SUNRISE && hour <= SUNSET) {
      sun.style.display = "block";
      arc(sun, (hour - SUNRISE) / (SUNSET - SUNRISE), d);
    } else {
      sun.style.display = "none";
    }
    // The moon is up from an hour after sunset to an hour before sunrise.
    var night = hour >= SUNSET + 1 ? hour - (SUNSET + 1) : hour < SUNRISE - 1 ? hour + 24 - (SUNSET + 1) : -1;
    var length = 24 - (SUNSET + 1) + (SUNRISE - 1);
    if (night >= 0) {
      moon.style.display = "block";
      arc(moon, night / length, d * 0.8);
    } else {
      moon.style.display = "none";
    }
  }
  timeOfDay();
  setInterval(timeOfDay, 60 * 1000);

  // Scene position in scenery units, and the metres it stands for.
  var targetX = null;
  var shownX = 0;
  var lastMeters = null;
  var lastUpdate = 0;
  var rate = 0;
  var mode = "none";
  var unitMeters = 1609.344;
  var unitLabel = "mi";
  var lastFrame = null;

  function size() {
    return { w: Math.max(window.innerWidth, 1), h: Math.max(window.innerHeight, 1) };
  }

  // Pixels per scenery unit at the current panel height.
  function scale() {
    return size().h / VIEW_H;
  }

  function viewWidth() {
    return size().w / scale();
  }

  function upm() {
    return UNITS_PER_METER[mode] || UNITS_PER_METER.none;
  }

  // MARK: Layers

  // The layers stack normally, so a near hill's white fill hides what is behind it, and
  // the whole scene is then multiplied onto the paper, as the page does with its one SVG.
  var scene = document.createElement("div");
  scene.setAttribute("style", "position:absolute;left:0;top:0;width:100%;height:100%;mix-blend-mode:multiply;");
  bg.appendChild(scene);
  LAYERS.forEach(function (layer, i) {
    layer.index = i;
    layer.div = document.createElement("div");
    layer.div.setAttribute("style", "position:absolute;left:0;top:0;width:0;height:100%;will-change:transform;" +
      "opacity:" + layer.opacity);
    scene.appendChild(layer.div);
    layer.tiles = {};
    layer.requested = {};
    layer.generation = 0;
  });

  function camera(layer) {
    return shownX * layer.factor;
  }

  // Bitmap pixels per scenery unit for new tiles.
  function tilePx() {
    return Math.min(scale() * (window.devicePixelRatio || 1), MAX_TILE_PX);
  }
  var renderedPx = null;

  function place(layer, el, index) {
    var s = scale();
    el.style.position = "absolute";
    el.style.top = "0";
    el.style.left = (index * CWID - layer.spill[0]) * s + "px";
    el.style.width = (CWID + layer.spill[0] + layer.spill[1]) * s + "px";
    el.style.height = VIEW_H * s + "px";
  }

  // Adds a finished tile in index order, so a later tile paints over an earlier one.
  function show(layer, index, el) {
    place(layer, el, index);
    var before = null;
    Object.keys(layer.tiles).forEach(function (key) {
      if (+key > index && (!before || +key < +before.dataset.index)) before = layer.tiles[key];
    });
    el.dataset.index = index;
    layer.div.insertBefore(el, before);
    layer.tiles[index] = el;
  }

  // The worker runs the page's own generator scripts: the random source, noise, geometry
  // helpers and the generator itself, but not the page's UI.
  function generatorSource() {
    var scripts = Array.prototype.slice.call(document.scripts).filter(function (el) { return !el.src; });
    var byId = function (id) {
      var el = scripts.find(function (s) { return s.id === id; });
      return el ? el.textContent : "";
    };
    var main = scripts.find(function (el) { return el.textContent.indexOf("function mountplanner") >= 0; });
    return [byId("PRNG"), byId("PerlinNoise"), byId("PolyTools"), byId("Util"), main ? main.textContent : ""].join("\n;\n");
  }

  // Runs in the worker. Plans each layer's chunks with the page's planner, keeps the pieces
  // in the layer's depth band, files them under the tile their x falls in, and draws a tile
  // once the chunks either side are planned (a piece can land up to 500 units from its
  // chunk). Drawing parses the generator's SVG — polylines and the odd sign — onto a canvas.
  function workerMain() {
    var layers = {};
    var queue = [];
    var busy = false;
    var POLY = /<polyline points='([^']*)' style='fill:([^;]*);stroke:([^;]*);stroke-width:([^']*)'\/>|<text font-size='([^']*)'[^>]*?style='fill:([^']*)'[^>]*?translate\(([^,]*),([^)]*)\) rotate\(([^)]*)\)'>([^<]*)<\/text>/g;

    function pieces(item, i) {
      switch (item.tag) {
        case "mount":
          return [
            { key: item.y - 10000, svg: water(item.x, item.y, i * 2) },
            { key: item.y, svg: Mount.mountain(item.x, item.y, i * 2 * Math.random()) },
          ];
        case "flatmount":
          return [{ key: item.y, svg: Mount.flatMount(item.x, item.y, 2 * Math.random() * Math.PI, {
            wid: 600 + Math.random() * 400, hei: 100, cho: 0.5 + Math.random() * 0.2,
          }) }];
        case "distmount":
          return [{ key: item.y, svg: Mount.distMount(item.x, item.y, Math.random() * 100, {
            hei: 150, len: randChoice([500, 1000, 1500]),
          }) }];
        case "boat":
          return [{ key: item.y, svg: Arch.boat01(item.x, item.y, Math.random(), {
            sca: item.y / 800, fli: randChoice([true, false]),
          }) }];
      }
      return [];
    }

    function plan(layer, upTo) {
      while (layer.planned < upTo) {
        var from = layer.planned;
        layer.planned += layer.cwid;
        mountplanner(from, from + layer.cwid).forEach(function (item, i) {
          if (item.y < layer.from || item.y >= layer.to) return;
          var index = Math.floor(item.x / layer.cwid);
          (layer.buckets[index] = layer.buckets[index] || []).push({ item: item, i: i });
        });
      }
    }

    function paint(ctx, markup) {
      var m;
      POLY.lastIndex = 0;
      while ((m = POLY.exec(markup))) {
        if (m[1] !== undefined) {
          var pts = m[1].trim().split(" ");
          if (pts.length < 2) continue;
          ctx.beginPath();
          for (var k = 0; k < pts.length; k++) {
            var c = pts[k].indexOf(",");
            var x = +pts[k].slice(0, c), y = +pts[k].slice(c + 1);
            if (k === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
          }
          if (m[2] !== "rgba(0,0,0,0)" && m[2] !== "none") { ctx.fillStyle = m[2]; ctx.fill(); }
          var w = +m[4];
          if (w > 0 && m[3] !== "rgba(0,0,0,0)" && m[3] !== "none") { ctx.lineWidth = w; ctx.strokeStyle = m[3]; ctx.stroke(); }
        } else {
          ctx.save();
          ctx.translate(+m[7], +m[8]);
          ctx.rotate((+m[9] * Math.PI) / 180);
          ctx.font = m[5] + "px Verdana";
          ctx.textAlign = "center";
          ctx.fillStyle = m[6];
          ctx.fillText(m[10], 0, 0);
          ctx.restore();
        }
      }
    }

    function tile(job) {
      var layer = layers[job.layer];
      if (!layer || layer.generation !== job.generation) return;
      plan(layer, (job.index + 2) * layer.cwid);
      var all = [];
      (layer.buckets[job.index] || []).forEach(function (entry) { all = all.concat(pieces(entry.item, entry.i)); });
      delete layer.buckets[job.index];
      all.sort(function (a, b) { return a.key - b.key; });
      var markup = all.map(function (p) { return p.svg; }).join("");
      var left = job.index * layer.cwid - job.spill[0];
      var width = layer.cwid + job.spill[0] + job.spill[1];
      if (typeof OffscreenCanvas === "undefined") {
        postMessage({ layer: job.layer, index: job.index, generation: job.generation, markup: markup, left: left, width: width });
        return;
      }
      var canvas = new OffscreenCanvas(Math.max(1, Math.round(width * job.px)), Math.max(1, Math.round(job.viewH * job.px)));
      var ctx = canvas.getContext("2d");
      ctx.scale(job.px, job.px);
      ctx.translate(-left, 0);
      paint(ctx, markup);
      var bitmap = canvas.transferToImageBitmap();
      postMessage({ layer: job.layer, index: job.index, generation: job.generation, bitmap: bitmap }, [bitmap]);
    }

    function next() {
      if (!queue.length) { busy = false; return; }
      busy = true;
      try { tile(queue.shift()); } catch (error) { postMessage({ error: String(error) }); }
      setTimeout(next, 0);
    }

    onmessage = function (e) {
      var m = e.data;
      if (m.type === "seed") {
        Math.seed(m.seed);
      } else if (m.type === "reset") {
        layers[m.layer] = { cwid: m.cwid, from: m.from, to: m.to, planned: m.start, buckets: {}, generation: m.generation };
        queue = queue.filter(function (job) { return job.layer !== m.layer; });
      } else if (m.type === "tile") {
        queue.push(m);
        if (!busy) next();
      }
    };
  }

  var worker = null;
  try {
    var source = "var window = self; var document = { addEventListener: function () {}, getElementById: function () { return null; } };\n" +
      generatorSource() + "\n;(" + workerMain.toString() + ")();";
    worker = new Worker(URL.createObjectURL(new Blob([source], { type: "text/javascript" })));
    worker.postMessage({ type: "seed", seed: typeof SEED !== "undefined" ? SEED + "-tiles" : String(Date.now()) });
    worker.onmessage = function (e) {
      var m = e.data;
      if (m.error) { console.log("landscape worker: " + m.error); return; }
      var layer = LAYERS[m.layer];
      if (!layer || m.generation !== layer.generation) { if (m.bitmap) m.bitmap.close(); return; }
      var el;
      if (m.bitmap) {
        el = document.createElement("canvas");
        el.width = m.bitmap.width;
        el.height = m.bitmap.height;
        var renderer = el.getContext("bitmaprenderer");
        if (renderer) {
          renderer.transferFromImageBitmap(m.bitmap);
        } else {
          el.getContext("2d").drawImage(m.bitmap, 0, 0);
          m.bitmap.close();
        }
      } else {
        el = document.createElementNS(SVG_NS, "svg");
        el.setAttribute("viewBox", m.left + " 0 " + m.width + " " + VIEW_H);
        el.setAttribute("preserveAspectRatio", "none");
        el.innerHTML = m.markup;
      }
      show(layer, m.index, el);
    };
  } catch (error) {
    console.log("landscape worker unavailable: " + error);
  }

  // Asks for every tile the layer will need soon that isn't already on its way.
  function request(layer) {
    if (!worker) return;
    var first = Math.floor(camera(layer) / CWID) - 1;
    var last = Math.floor((camera(layer) + viewWidth()) / CWID) + LOOKAHEAD_CHUNKS;
    for (var index = first; index <= last; index++) {
      if (layer.requested[index]) continue;
      layer.requested[index] = true;
      worker.postMessage({ type: "tile", layer: layer.index, index: index, generation: layer.generation,
        spill: layer.spill, px: renderedPx, viewH: VIEW_H });
    }
  }

  // The nearest layer is asked first, as it runs out soonest.
  function requestAll() {
    for (var i = LAYERS.length - 1; i >= 0; i--) request(LAYERS[i]);
  }

  // Drops tiles the rider has left behind, so a long ride doesn't hold every hill it passed.
  function prune(layer) {
    var behind = Math.floor(camera(layer) / CWID) - 2;
    Object.keys(layer.tiles).forEach(function (index) {
      if (+index < behind) {
        layer.div.removeChild(layer.tiles[index]);
        delete layer.tiles[index];
      }
    });
    Object.keys(layer.requested).forEach(function (index) {
      if (+index < behind) delete layer.requested[index];
    });
  }

  // Starts a layer over at the current position: the first scene, after a jump (the panel
  // opened mid-workout), or when the panel's size changes how sharp the tiles need to be.
  function restart(layer) {
    layer.generation++;
    layer.div.innerHTML = "";
    layer.tiles = {};
    layer.requested = {};
    renderedPx = tilePx();
    if (!worker) return;
    worker.postMessage({ type: "reset", layer: layer.index, generation: layer.generation, cwid: CWID,
      from: layer.from, to: layer.to, start: (Math.floor(camera(layer) / CWID) - 3) * CWID });
  }

  // MARK: Overlay

  function line(x1, y1, x2, y2) {
    return "<line x1='" + x1 + "' y1='" + y1 + "' x2='" + x2 + "' y2='" + y2 + "'/>";
  }

  // Two-link leg from hip to foot: the knee sits on the circle of points a thigh's length
  // from both, on the side `bend` points to.
  function knee(hx, hy, fx, fy, len, bend) {
    var dx = fx - hx, dy = fy - hy;
    var d = Math.min(Math.hypot(dx, dy), 2 * len - 0.01);
    var reach = Math.sqrt(Math.max(len * len - (d / 2) * (d / 2), 0));
    var mx = (hx + fx) / 2, my = (hy + fy) / 2;
    var n = Math.hypot(dx, dy) || 1;
    return [mx - (dy / n) * reach * bend, my + (dx / n) * reach * bend];
  }

  // Local coordinates: feet on y = 0, about 40 units tall, facing right.
  function runner(meters) {
    var phase = (meters / 2.4) * 2 * Math.PI;
    var bob = -Math.abs(Math.sin(phase)) * 1.4;
    var hip = [-1, -17 + bob];
    var out = "<circle cx='1.5' cy='" + (-36 + bob) + "' r='3.6' fill='" + INK + "'/>";
    out += line(1, -31 + bob, hip[0], hip[1]);
    [0, Math.PI].forEach(function (offset) {
      var swing = Math.sin(phase + offset) * 0.75;
      var foot = [hip[0] + Math.sin(swing) * 15, Math.min(hip[1] + Math.cos(swing) * 15, 0)];
      var k = knee(hip[0], hip[1], foot[0], foot[1], 9, -1);
      out += line(hip[0], hip[1], k[0], k[1]) + line(k[0], k[1], foot[0], foot[1]);
      var arm = -swing;
      var elbow = [1 + Math.sin(arm) * 6, -29 + bob + Math.cos(arm) * 6];
      out += line(1, -29 + bob, elbow[0], elbow[1]) +
        line(elbow[0], elbow[1], elbow[0] + Math.sin(arm + 1.6) * 5, elbow[1] + Math.cos(arm + 1.6) * 5);
    });
    return out;
  }

  function bike(meters) {
    var wheel = (meters / 2.1) * 2 * Math.PI;
    var crank = (meters / 6.5) * 2 * Math.PI;
    var out = "";
    [-11, 11].forEach(function (cx) {
      out += "<circle cx='" + cx + "' cy='-8' r='8' fill='none'/>";
      for (var i = 0; i < 2; i++) {
        var a = wheel + (i * Math.PI) / 2;
        out += line(cx - Math.cos(a) * 7, -8 - Math.sin(a) * 7, cx + Math.cos(a) * 7, -8 + Math.sin(a) * 7);
      }
    });
    // Frame: rear axle, bottom bracket, saddle, head tube, front axle.
    out += line(-11, -8, 0, -8) + line(0, -8, -4, -20) + line(-4, -20, -11, -8) +
      line(-4, -20, 8, -21) + line(0, -8, 8, -21) + line(8, -21, 11, -8) + line(8, -21, 9, -24);
    var hip = [-4, -22];
    out += line(hip[0], hip[1], 5, -31) + "<circle cx='8' cy='-35' r='3.4' fill='" + INK + "'/>" +
      line(5, -31, 9, -24);
    [0, Math.PI].forEach(function (offset) {
      var pedal = [Math.cos(crank + offset) * 4, -8 + Math.sin(crank + offset) * 4];
      // Knees forward, toward the bars, the same side as the runner's.
      var k = knee(hip[0], hip[1], pedal[0], pedal[1], 9.5, -1);
      out += line(hip[0], hip[1], k[0], k[1]) + line(k[0], k[1], pedal[0], pedal[1]);
    });
    return out;
  }

  // A repeatable 0…1 from an integer, so each foreground slot looks the same every time
  // it scrolls into view.
  function hash(n, salt) {
    var x = Math.sin(n * 127.1 + salt * 311.7) * 43758.5453;
    return x - Math.floor(x);
  }

  // Grass tufts and stones below the ground line, moving faster than the ground: the
  // nearest thing in the scene, and the strongest cue of speed.
  function foreground(sz, s, ground) {
    var spacing = 60;
    var camera = shownX * FOREGROUND_FACTOR;
    var first = Math.floor(camera / spacing) - 1;
    var last = Math.ceil((camera + sz.w / s) / spacing) + 1;
    var out = "";
    for (var k = first; k <= last; k++) {
      if (hash(k, 1) < 0.55) continue;
      var x = (k * spacing + hash(k, 2) * spacing - camera) * s;
      // Rooted from just above the ground line to the bottom edge, and sized to the panel.
      var y = ground - sz.h * 0.02 + hash(k, 3) * (sz.h - ground + sz.h * 0.02);
      var size = (0.6 + hash(k, 4) * 0.8) * sz.h * 0.06;
      if (hash(k, 5) < 0.25) {
        // A stone: a flat ink blot with a lighter wash.
        out += "<path d='M" + (x - size) + "," + y + " Q" + (x - size * 0.6) + "," + (y - size * 0.8) + " " + x + "," + (y - size * 0.7) +
          " Q" + (x + size * 0.9) + "," + (y - size * 0.5) + " " + (x + size) + "," + y + " Z' fill='rgba(28,24,20,0.16)' stroke='" + INK + "' stroke-width='1'/>";
      } else {
        // A tuft: a few blades leaning in the wind of passing.
        var blades = 3 + Math.floor(hash(k, 6) * 3);
        for (var b = 0; b < blades; b++) {
          var bx = x + (b - blades / 2) * size * 0.25;
          var lean = -size * (0.2 + hash(k * 7 + b, 7) * 0.5);
          var tall = size * (0.8 + hash(k * 7 + b, 8) * 0.9);
          out += "<path d='M" + bx + "," + y + " Q" + (bx + lean * 0.3) + "," + (y - tall * 0.6) + " " + (bx + lean) + "," + (y - tall) +
            "' fill='none' stroke='" + INK + "' stroke-width='1.2' stroke-linecap='round'/>";
        }
      }
    }
    return out;
  }

  function drawOverlay(meters) {
    var sz = size();
    var s = scale();
    var ground = sz.h * 0.93;
    var riderX = sz.w * 0.22;
    var unitPerMeter = upm();
    var out = "";

    // The ground slides with the nearest hills; its dashes are what make a slow run read
    // as moving.
    out += "<line x1='0' y1='" + ground + "' x2='" + sz.w + "' y2='" + ground + "' stroke='rgba(0,0,0,0.28)'" +
      " stroke-width='1.2' stroke-dasharray='22 7 5 7' stroke-dashoffset='" + shownX * s + "'/>";

    // A post at every whole mile or kilometre within view.
    var unitPx = unitMeters * unitPerMeter * s;
    var here = meters * unitPerMeter * s;
    for (var k = Math.max(1, Math.ceil((here - riderX) / unitPx)); k * unitPx - here + riderX < sz.w + 40; k++) {
      var px = k * unitPx - here + riderX;
      out += "<line x1='" + px + "' y1='" + (ground - 14) + "' x2='" + px + "' y2='" + ground + "' stroke='" + INK + "' stroke-width='1.4'/>" +
        "<text x='" + (px + 3) + "' y='" + (ground - 6) + "' font-family='Georgia,serif' font-size='10' fill='" + INK + "'>" +
        k + " " + unitLabel + "</text>";
    }

    if (mode === "run" || mode === "ride") {
      var figure = mode === "run" ? runner(meters) : bike(meters);
      var fs = Math.max(0.7, Math.min(sz.h / 160, 2.4));
      out += "<g transform='translate(" + riderX + "," + ground + ") scale(" + fs + ")' stroke='" + INK + "'" +
        " stroke-width='1.6' stroke-linecap='round' fill='none'>" + figure + "</g>";
    }

    out += foreground(sz, s, ground);
    out += "<text x='12' y='24' font-family='Georgia,serif' font-size='16' fill='" + INK + "'>" +
      (meters / unitMeters).toFixed(2) + " " + unitLabel + "</text>";
    overlay.innerHTML = out;
  }

  // MARK: Motion

  // Frame times since the app last asked, for its usage data (only sent if the athlete
  // opted in): frames drawn, and how many took over 20 and 33 ms.
  var frameStats = { frames: 0, over20: 0, over33: 0 };

  function frame(t) {
    if (lastFrame !== null) {
      var took = t - lastFrame;
      frameStats.frames += 1;
      if (took > 20) frameStats.over20 += 1;
      if (took > 33) frameStats.over33 += 1;
    }
    var dt = lastFrame === null ? 0 : Math.min((t - lastFrame) / 1000, 0.25);
    lastFrame = t;
    if (targetX !== null) {
      // Updates arrive at 2 Hz. Between them the scene carries on at the speed the last
      // ones showed (for up to a second, in case they stop), and eases onto that line, so
      // the motion is steady rather than a lurch toward each update.
      var since = Math.min((t - lastUpdate) / 1000, 1);
      var predicted = targetX + rate * since;
      var next = shownX + (predicted - shownX) * (1 - Math.exp(-dt * 3));
      shownX = Math.max(shownX, next);
      var s = scale();
      LAYERS.forEach(function (layer) {
        layer.div.style.transform = "translate3d(" + -camera(layer) * s + "px,0,0)";
        prune(layer);
      });
      requestAll();
      var shownMeters = lastMeters - (targetX - shownX) / upm();
      drawOverlay(Math.max(shownMeters, 0));
    }
    requestAnimationFrame(frame);
  }

  window.addEventListener("resize", function () {
    timeOfDay();
    if (renderedPx !== null && Math.abs(tilePx() / renderedPx - 1) > 0.3) {
      // Much bigger or smaller: draw the tiles again at the new size.
      LAYERS.forEach(restart);
      return;
    }
    LAYERS.forEach(function (layer) {
      Object.keys(layer.tiles).forEach(function (index) { place(layer, layer.tiles[index], +index); });
    });
  });

  window.trainpaneLandscape = {
    // "frames,over20,over33" since the last call, then zero again.
    takeFrameStats: function () {
      var out = frameStats.frames + "," + frameStats.over20 + "," + frameStats.over33;
      frameStats = { frames: 0, over20: 0, over33: 0 };
      return out;
    },
    // `meters` only ever grows within one scene; the app reloads the page (new seed)
    // when it starts again from zero.
    update: function (meters, newMode, newUnitMeters, newUnitLabel) {
      meters = Math.max(meters, 0);
      var now = performance.now();
      mode = newMode;
      unitMeters = newUnitMeters;
      unitLabel = newUnitLabel;
      if (targetX === null) {
        // The first update places the scene; the scenery's own position is arbitrary.
        targetX = shownX = meters * upm();
        lastMeters = meters;
        lastUpdate = now;
        LAYERS.forEach(restart);
        return;
      }
      // Distance is added at the current mode's scale, so a change of figure never jumps.
      var dx = Math.max(meters - lastMeters, 0) * upm();
      var dt = Math.max((now - lastUpdate) / 1000, 0.05);
      lastMeters = meters;
      lastUpdate = now;
      targetX += dx;
      rate += (dx / dt - rate) * 0.5;
      if (targetX - shownX > 2 * viewWidth()) {
        // Far behind (the panel reopened mid-workout): jump rather than race to catch up.
        shownX = targetX;
        LAYERS.forEach(restart);
      }
    },
  };

  requestAnimationFrame(frame);
})();
