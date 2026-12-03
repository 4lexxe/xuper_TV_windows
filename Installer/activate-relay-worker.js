// Xuper TV — relay de activación (Cloudflare Worker)
// ─────────────────────────────────────────────────
// El endpoint v8/active del portal está geo-bloqueado para algunas regiones
// (portal100024). Este Worker reenvía UN SOLO endpoint desde la red de
// Cloudflare (egress US), permitiendo la activación.
//
// NO es un proxy abierto: solo reenvía POST al path fijo de abajo.
// El body viaja cifrado (3DES) y va por TLS end-to-end — el worker no puede
// leer ni modificar el contenido.
//
// Deploy (5 min, gratis):
//   1. cloudflare.com → cuenta gratis → Workers & Pages → Create Worker
//   2. Pegar este código → Deploy
//   3. En la app: abrir domains.json (junto a XuperApp.exe) y agregar
//        "activate_proxy": ["relay+https://TU-SUBDOMINIO.workers.dev/activar"]
//   4. Reiniciar la app → la activación usa el relay automáticamente.
//
// Nota: si el portal bloquea también el egress de Cloudflare, el mismo esquema
// sirve en cualquier VPS/host — basta un POST forward de este mismo endpoint.

const UPSTREAM = "https://eajmnp.hcgv1dt8.com/api/portalCore/v8/active";

// Headers de plataforma requeridos por el portal (sin ellos: portal200001)
const PASSTHROUGH = [
  "apk", "apkver", "spkgver", "user-agent", "content-type",
  "x-request-trace", "x-client-meta",
];

export default {
  async fetch(request) {
    // Health check / dedo amigo: cualquier no-POST confirma que el relay vive
    if (request.method !== "POST") {
      return new Response("Xuper TV activate relay OK", { status: 200 });
    }
    const headers = {};
    for (const key of PASSTHROUGH) {
      const v = request.headers.get(key);
      if (v) headers[key] = v;
    }
    const resp = await fetch(UPSTREAM, {
      method: "POST",
      headers,
      body: await request.arrayBuffer(),
    });
    return new Response(await resp.arrayBuffer(), {
      status: resp.status,
      headers: { "content-type": "application/json" },
    });
  },
};
