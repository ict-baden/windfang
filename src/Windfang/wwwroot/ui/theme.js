// SPDX-License-Identifier: MIT
// Läuft vor dem ersten Bild: setzt das zuletzt gewählte Design, damit die Seite nicht hell aufblitzt.
(function () {
  try {
    var theme = localStorage.getItem('windfang.theme');
    if (theme === 'light' || theme === 'dark') document.documentElement.dataset.theme = theme;
  } catch (e) { /* Speicher gesperrt: Design des Systems */ }
})();
