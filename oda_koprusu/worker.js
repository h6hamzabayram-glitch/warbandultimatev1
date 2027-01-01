import { DurableObject } from "cloudflare:workers";

const MAX_PLAYERS = 16;
const TIMEOUT = 15000;
const FIGHT_TIMEOUT = 1800000;
const MAX_FIGHTS = 20;

export class Room extends DurableObject {
  players = new Map();
  peers = new Map();
  relay = "";
  hostSeen = 0;

  fetch() {
    const [client, server] = Object.values(new WebSocketPair());
    this.ctx.acceptWebSocket(server);
    return new Response(null, { status: 101, webSocket: client });
  }

  async webSocketMessage(socket, message) {
    const space = message.indexOf(" ");
    const id = message.slice(0, space);
    let text = "";
    try {
      const response = await this.route(new URL(message.slice(space + 1), "https://room"));
      text = await response.text();
    } catch (error) {
      console.error(error);
    }
    socket.send(id + " " + text);
  }

  route(url) {
    if (url.pathname === "/host" || url.pathname === "/join") return this.battle(url);
    if (url.pathname.startsWith("/b/")) return this.ctx.blockConcurrencyWhile(() => this.shared(url));
    if (url.pathname === "/view") return this.ctx.blockConcurrencyWhile(() => this.view(url));
    if (url.pathname !== "/sync") return new Response("");
    const query = url.searchParams;
    const uid = query.get("u");
    const x = Number(query.get("x"));
    const y = Number(query.get("y"));
    if (!uid || !Number.isInteger(x) || !Number.isInteger(y)) return new Response("ERROR", { status: 400 });
    const now = Date.now();
    for (const [key, player] of this.players) {
      if (now - player.seen > (player.fight ? FIGHT_TIMEOUT : TIMEOUT)) this.players.delete(key);
    }
    let me = this.players.get(uid);
    if (!me) {
      const used = new Set([...this.players.values()].map((player) => player.id));
      let id = 1;
      while (used.has(id)) id++;
      if (id > MAX_PLAYERS) return new Response("ERROR", { status: 403 });
      me = { id, moved: 0 };
      this.players.set(uid, me);
    }
    let name = (query.get("n") || "").replace(/[^\p{L}\p{N} _-]/gu, "").slice(0, 20);
    me.base = name;
    if (!/\p{L}/u.test(name)) name = "Oyuncu " + me.id;
    const mode = Number(query.get("s")) || 0;
    const fight = mode === 1 || mode === 2;
    if (fight !== !!me.fight) me.moved = now;
    const elapsed = now - me.seen;
    const recent = elapsed > 0 && elapsed < 5000;
    const vx = recent ? (x - me.x) / elapsed : 0;
    const vy = recent ? (y - me.y) / elapsed : 0;
    if (vx || vy) me.moved = now;
    const troops = Number(query.get("c"));
    if (Number.isInteger(troops) && troops > 0) name += ` (${troops})`;
    if (fight) name += " - Savasta";
    Object.assign(me, { x, y, vx: fight ? 0 : vx, vy: fight ? 0 : vy, name, fight, mode, seen: now });
    const others = [...this.players.values()].filter((player) => player !== me).sort((a, b) => a.id - b.id);
    const moving = [...this.players.values()].some((player) => now - player.moved < 3000);
    const interval = Math.max(moving ? 250 : 1000, this.players.size * 60);
    const mask = others.reduce((bits, player) => bits | (1 << (player.id - 1)), 0);
    const parts = [7777, interval, mask];
    for (const other of others) {
      const age = Math.min(now - other.seen + 250, 1500);
      parts.push(other.fight ? other.id + other.mode * 100 : other.id, Math.round(other.x + other.vx * age), Math.round(other.y + other.vy * age), other.name);
    }
    return new Response(parts.join("|"));
  }

  async fights() {
    const stored = await this.ctx.storage.list({ prefix: "fight:" });
    return [...stored.values()].sort((a, b) => a.at - b.at);
  }

  async current() {
    const storage = this.ctx.storage;
    const now = Date.now();
    let fights = await this.fights();
    const active = await storage.get("active");
    let fight = active && fights.find((item) => item.id === active.id && !item.lost);
    if (fight && now - active.at > FIGHT_TIMEOUT) {
      await storage.delete("fight:" + fight.id);
      fights = fights.filter((item) => item !== fight);
      fight = undefined;
    }
    if (!fight) {
      fight = fights.find((item) => !item.lost);
      if (fight) await storage.put("active", { id: fight.id, at: now });
    }
    return fight;
  }

  remaining(data) {
    const rows = new Map();
    for (const stack of data.stacks) {
      if (stack.troop === 0) continue;
      const key = stack.side + "." + stack.troop;
      const row = rows.get(key) || [stack.side, stack.troop, 0];
      row[2] += stack.count;
      rows.set(key, row);
    }
    for (const [side, troop, count] of data.lost || data.now || []) {
      const row = rows.get(side + "." + troop);
      if (row) row[2] -= count;
    }
    return [...rows.values()].filter((row) => row[2] > 0);
  }

  async view(url) {
    const query = url.searchParams;
    const me = this.players.get(query.get("u"));
    if (!me) return new Response("0");
    me.army = (query.get("a") || "").split("_").filter(Boolean).map((item) => item.split(".").map(Number)).slice(0, 30);
    const others = [...this.players.values()].filter((player) => player !== me).sort((a, b) => a.id - b.id);
    if (!others.length) return new Response("0");
    const target = others[(Number(query.get("i")) || 0) % others.length];
    const data = target.fight && (await this.fights()).find((item) => !item.lost && item.stacks.some((stack) => stack.name === target.base));
    let allies = target.army || [];
    let foes = [];
    let enemy = "-";
    if (data) {
      const rows = this.remaining(data);
      const pick = (side) => rows.filter((row) => row[0] === side).slice(0, 30).map((row) => [row[1], row[2]]);
      allies = pick(0);
      foes = pick(1);
      enemy = data.enemyName || "Dusman";
    }
    return new Response([7786, target.id, allies.length, foes.length, ...allies.flat(), ...foes.flat(), enemy].join("|"));
  }

  async shared(url) {
    const storage = this.ctx.storage;
    const query = url.searchParams;
    const name = (query.get("n") || "").replace(/[^\p{L}\p{N} _-]/gu, "").slice(0, 20);
    const list = (key) => (query.get(key) || "").split("_").filter(Boolean).map((item) => item.split(".").map(Number));
    const none = () => new Response("0");
    const save = (fight) => storage.put("fight:" + fight.id, fight);
    const load = (id) => storage.get("fight:" + id);
    const joining = url.pathname === "/b/add" && Number(query.get("t")) === 0;
    const joined = (ok) => (joining ? new Response("7784|" + ok) : none());

    if (url.pathname === "/b/add" || url.pathname === "/b/gear") {
      const token = Number(query.get("t"));
      let data = await load(token > 0 ? token : await storage.get("join:" + name));
      if (!data && token > 0) {
        data = { id: token, at: Date.now(), owner: name, stacks: [], gear: {}, players: [], lost: null, win: 0, claimed: [] };
        const ended = (await this.fights()).filter((item) => item.lost);
        const extra = (await this.fights()).length + 1 - MAX_FIGHTS;
        for (const old of ended.slice(0, Math.max(extra, 0))) await storage.delete("fight:" + old.id);
      }
      if (!data || data.lost) return joined(0);
      if (url.pathname === "/b/gear") {
        data.gear[name + "/" + Number(query.get("h"))] = list("g");
      } else {
        const side = Number(query.get("s")) === 1 ? 1 : 0;
        const party = Number(query.get("p"));
        if (data.stacks.some((stack) => stack.name === name && stack.party === party)) return joined(1);
        if (side === 1 && party === Number(query.get("e"))) data.enemyName = (query.get("m") || "").replace(/[|^{}]/g, "").slice(0, 40);
        for (const [troop, count] of list("a")) {
          data.stacks.push({ name, side, party, troop, count });
          if (troop === 0) data.players.push(name);
        }
      }
      await save(data);
      return joined(1);
    }

    if (url.pathname === "/b/check") {
      const data = await load(await storage.get("join:" + name));
      return new Response("7785|" + (data && !data.lost ? 1 : 0));
    }

    if (url.pathname === "/b/live") {
      const data = await load(Number(query.get("t")));
      const now = list("l");
      if (data && !data.lost && JSON.stringify(data.now || []) !== JSON.stringify(now)) {
        data.now = now;
        await save(data);
      }
      return none();
    }

    if (url.pathname === "/b/get") {
      const data = await this.current();
      if (!data) return none();
      const from = Number(query.get("n")) || 0;
      const entries = [];
      for (const stack of data.stacks.slice(from)) {
        const gear = (data.gear[stack.name + "/" + stack.troop] || []).map(([slot, item]) => [2, stack.troop, slot, item]);
        if (entries.length + gear.length + 1 > 25) break;
        entries.push(...gear, [stack.side, stack.troop, stack.count, 0]);
      }
      return new Response([7778, data.id, from, entries.length, 0, ...entries.flat()].join("|"));
    }

    if (url.pathname === "/b/who") {
      const data = await this.current();
      const hero = data ? data.players.indexOf(name) + 1 : 0;
      return hero ? new Response([7782, Number(query.get("i")), hero].join("|")) : none();
    }

    if (url.pathname === "/b/info") {
      const id = Number(query.get("f"));
      const friend = [...this.players.values()].find((player) => player.id === id);
      const data = friend && (await this.fights()).find((item) => !item.lost && item.stacks.some((stack) => stack.name === friend.base));
      if (!data) return none();
      await storage.put("join:" + name, data.id);
      const rows = this.remaining(data);
      const totals = [0, 0];
      for (const [side, , count] of rows) totals[side] += count;
      const shown = rows.slice(0, 40);
      return new Response([7783, ...totals, shown.length, ...shown.flat(), data.enemyName || "Dusman"].join("|"));
    }

    if (url.pathname === "/b/end") {
      const data = await load(Number(query.get("t")));
      if (data && !data.lost) {
        data.lost = list("l");
        data.win = Number(query.get("w")) === 1 ? 1 : 0;
        await save(data);
      }
      return none();
    }

    if (url.pathname === "/b/result") {
      const joined = (await this.fights()).filter((item) => !item.claimed.includes(name) && item.stacks.some((stack) => stack.name === name));
      const data = joined.find((item) => item.lost);
      if (!data) return joined.length ? new Response("7780|0|0") : none();
      const mine = [];
      for (const [side, troop, total] of data.lost) {
        let left = total;
        for (const stack of data.stacks) {
          if (stack.side !== side || stack.troop !== troop) continue;
          const taken = Math.min(left, stack.count);
          left -= taken;
          const own = stack.party === -1 ? stack.name === name : name === data.owner;
          if (own && taken > 0) mine.push([side, stack.party, troop, taken]);
        }
      }
      data.pages = data.pages || {};
      const from = Number(query.get("f")) === 1 ? data.pages[name] || 0 : 0;
      const page = mine.slice(from, from + 25);
      data.pages[name] = from + page.length;
      if (page.length < 25) data.claimed.push(name);
      if (data.stacks.every((stack) => data.claimed.includes(stack.name))) await storage.delete("fight:" + data.id);
      else await save(data);
      return new Response([7779, data.win, page.length, ...page.flat()].join("|"));
    }
    return none();
  }

  battle(url) {
    const now = Date.now();
    for (const [ip, seen] of this.peers) {
      if (now - seen > 120000) this.peers.delete(ip);
    }
    if (url.pathname === "/host") {
      this.relay = url.searchParams.get("relay") || "";
      this.hostSeen = now;
      return new Response([...this.peers.keys()].join("\n"));
    }
    const ip = url.searchParams.get("ip") || "";
    if (/^\d{1,3}(\.\d{1,3}){3}$/.test(ip) && (this.peers.has(ip) || this.peers.size < 16)) this.peers.set(ip, now);
    return new Response(now - this.hostSeen < 15000 ? this.relay : "");
  }
}

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    if (url.pathname !== "/ws" && url.pathname !== "/turn") return new Response("Warband Co-op");
    if (url.pathname === "/turn") {
      const reply = await fetch(`https://rtc.live.cloudflare.com/v1/turn/keys/${env.TURN_KEY_ID}/credentials/generate-ice-servers`, {
        method: "POST",
        headers: { Authorization: `Bearer ${env.TURN_TOKEN}`, "Content-Type": "application/json" },
        body: JSON.stringify({ ttl: 43200 }),
      });
      if (!reply.ok) return new Response("turn hatasi " + reply.status, { status: 502 });
      const data = await reply.json();
      const server = [data.iceServers].flat().find((item) => item.username);
      return new Response(server.username + "\n" + server.credential);
    }
    const room = url.searchParams.get("r");
    if (!/^\d{3,4}$/.test(room || "") || request.headers.get("Upgrade") !== "websocket") return new Response("oda hatasi", { status: 400 });
    return env.ROOMS.get(env.ROOMS.idFromName("KLR-" + room)).fetch(request);
  },
};
