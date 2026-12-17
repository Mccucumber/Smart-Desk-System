// Öğrenci ekranı ve yönetici panelinin ortak masa gösterimi
const statusLabels = { AVAILABLE: "Müsait", RESERVED: "Rezerve", OCCUPIED: "Dolu", BREAK: "Molada", WRONG_CARD: "Hatalı kart", CLOSED: "Kapalı" };

// Masanın kuşbakışı çizimi: doluyken lamba yanar ve biri oturur, molada kahve, rezervede ayrılmış kartı görünür
function scene(status) {
  const busy = status === "OCCUPIED";
  const onDesk = {
    WRONG_CARD: `<rect x="134" y="36" width="52" height="32" rx="5" fill="currentColor"/><path d="M152 44l16 16M168 44l-16 16" stroke="#1c2732" stroke-width="5" stroke-linecap="round"/>`,
    RESERVED: `<rect x="138" y="38" width="44" height="26" rx="4" fill="currentColor"/><path d="M146 47h28M146 55h18" stroke="#1c2732" stroke-width="3" stroke-linecap="round"/>`,
    BREAK: `<path d="M153 36c-3-4 3-5 0-10M163 36c-3-4 3-5 0-10" fill="none" stroke="#f0f4f8" stroke-width="2.5" stroke-linecap="round"/><path d="M172 45h5a7 7 0 0 1 0 14h-6" fill="none" stroke="currentColor" stroke-width="4"/><path d="M143 41h30v14a11 11 0 0 1-11 11h-8a11 11 0 0 1-11-11z" fill="currentColor"/><path d="M139 72h38" stroke="currentColor" stroke-width="4" stroke-linecap="round"/>`,
    CLOSED: `<circle cx="160" cy="52" r="17" fill="none" stroke="currentColor" stroke-width="4"/><path d="M149 52h22" stroke="currentColor" stroke-width="5" stroke-linecap="round"/>`,
    OCCUPIED: `<rect x="137" y="40" width="46" height="28" rx="3" fill="#f0f4f8"/><path d="M160 40v28M143 48h11M143 55h11M166 48h11M166 55h11" stroke="#98a7b5" stroke-width="2"/>`
  }[status] ?? "";
  const seat = busy
    ? `<rect x="130" y="90" width="60" height="30" rx="15" fill="currentColor"/><circle cx="160" cy="97" r="14" fill="#f0f4f8"/>`
    : `<rect x="136" y="${status === "AVAILABLE" ? 100 : 91}" width="48" height="26" rx="9" fill="none" stroke="currentColor" stroke-width="3"/>`;
  return `<svg viewBox="0 0 320 138" aria-hidden="true">
    <rect x="66" y="18" width="188" height="64" rx="8" fill="#1c2732" stroke="currentColor" stroke-width="2"/>
    ${busy ? `<circle cx="92" cy="40" r="34" fill="#ffe9a8" opacity=".2"/>` : ""}
    <circle cx="92" cy="40" r="9" fill="${busy ? "#ffe9a8" : "#293643"}" stroke="#98a7b5" stroke-width="2"/>
    ${onDesk}${seat}</svg>`;
}
