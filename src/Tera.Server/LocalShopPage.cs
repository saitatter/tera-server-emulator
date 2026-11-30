// SPDX-License-Identifier: AGPL-3.0-only

using System.Text;

namespace Tera.Server;

/// <summary>
/// Self-contained, ES5/Awesomium-compatible HTML UI for the local TERA Shop (/shop).
/// Uses classic XMLHttpRequest and simple layout so it renders cleanly inside TERA.exe's embedded browser.
/// </summary>
internal static class LocalShopPage
{
    public static readonly byte[] HtmlBytes = Encoding.UTF8.GetBytes("""
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<title>TERA Shop (Local GF 115.02)</title>
<style>
  * { box-sizing: border-box; }
  body {
    margin: 0;
    padding: 0;
    background: #10151e;
    color: #e6edf7;
    font-family: "Segoe UI", Tahoma, Arial, sans-serif;
    font-size: 13px;
  }
  .topbar {
    background: #182130;
    border-bottom: 1px solid #2c3c55;
    padding: 10px 16px;
    overflow: hidden;
  }
  .brand {
    float: left;
    font-size: 16px;
    font-weight: bold;
    color: #f0c36d;
    letter-spacing: 0.4px;
    line-height: 28px;
  }
  .controls {
    float: right;
  }
  .controls input, .controls select, .controls button {
    background: #0d121a;
    color: #e6edf7;
    border: 1px solid #32445f;
    padding: 5px 8px;
    font-size: 12px;
    margin-left: 6px;
  }
  .controls button {
    background: #2b5b94;
    border-color: #3f76b8;
    cursor: pointer;
  }
  .controls button:hover { background: #366fb2; }
  .banner {
    display: none;
    padding: 8px 16px;
    font-size: 12px;
    border-bottom: 1px solid #2c3c55;
  }
  .banner.ok { display: block; background: #173326; color: #9be7bc; }
  .banner.err { display: block; background: #3a1b1f; color: #f6a5ae; }
  .layout {
    width: 100%;
    border-collapse: collapse;
  }
  .sidebar {
    width: 185px;
    vertical-align: top;
    background: #141c28;
    border-right: 1px solid #253349;
    padding: 10px 8px;
  }
  .cat-btn {
    display: block;
    width: 100%;
    text-align: left;
    background: transparent;
    color: #c7d5ea;
    border: 1px solid transparent;
    padding: 7px 9px;
    margin-bottom: 4px;
    cursor: pointer;
    font-size: 12px;
  }
  .cat-btn:hover { background: #1d2839; }
  .cat-btn.active {
    background: #23344d;
    border-color: #466a9b;
    color: #f5cf82;
    font-weight: bold;
  }
  .cat-count {
    float: right;
    color: #7f95b5;
    font-weight: normal;
  }
  .main {
    vertical-align: top;
    padding: 12px 14px;
  }
  .meta-bar {
    color: #8fa4c4;
    margin-bottom: 10px;
    overflow: hidden;
  }
  .pager { float: right; }
  .pager button {
    background: #1c2738;
    color: #d6e2f3;
    border: 1px solid #32445f;
    padding: 3px 9px;
    cursor: pointer;
    margin-left: 4px;
  }
  .pager button:disabled { opacity: 0.4; cursor: default; }
  .cards { font-size: 0; }
  .card {
    display: inline-block;
    vertical-align: top;
    width: 242px;
    min-height: 148px;
    margin: 0 10px 10px 0;
    padding: 10px;
    background: #17202e;
    border: 1px solid #2a3950;
    font-size: 12px;
  }
  .card-title {
    font-weight: bold;
    font-size: 13px;
    margin-bottom: 4px;
    color: #f1f5fb;
  }
  .r0 { color: #d8dee9; }
  .r1 { color: #7ee081; }
  .r2 { color: #67b7ff; }
  .r3 { color: #f6c967; }
  .r4 { color: #e28cff; }
  .card-sub {
    color: #879bb8;
    font-size: 11px;
    margin-bottom: 6px;
  }
  .card-tip {
    color: #b7c6dc;
    font-size: 11px;
    line-height: 1.35;
    height: 46px;
    overflow: hidden;
    margin-bottom: 8px;
  }
  .card-foot { overflow: hidden; }
  .price {
    float: left;
    color: #f0c36d;
    font-weight: bold;
    line-height: 26px;
  }
  .buy-btn {
    float: right;
    background: #2f6c47;
    color: #ffffff;
    border: 1px solid #449664;
    padding: 4px 10px;
    cursor: pointer;
    font-size: 12px;
  }
  .buy-btn:hover { background: #3b8659; }
  .buy-btn:disabled { opacity: 0.5; cursor: default; }
  .empty {
    padding: 28px;
    text-align: center;
    color: #8fa4c4;
    background: #161f2d;
    border: 1px solid #26344a;
  }
</style>
</head>
<body>
  <div class="topbar">
    <div class="brand">TERA SHOP &mdash; Local GF 115.02 Catalog</div>
    <div class="controls">
      <label for="playerSelect">Character:</label>
      <select id="playerSelect"></select>
      <input id="searchBox" type="text" placeholder="Search items or ID..." />
      <button id="searchBtn" type="button">Search</button>
    </div>
  </div>
  <div id="banner" class="banner"></div>
  <table class="layout">
    <tr>
      <td class="sidebar" id="sidebar"></td>
      <td class="main">
        <div class="meta-bar">
          <span id="summaryText">Loading catalog...</span>
          <span class="pager">
            <button id="prevBtn" type="button">&laquo; Prev</button>
            <span id="pageText">1 / 1</span>
            <button id="nextBtn" type="button">Next &raquo;</button>
          </span>
        </div>
        <div id="cards" class="cards"></div>
      </td>
    </tr>
  </table>

<script>
(function () {
  var state = {
    category: "All",
    q: "",
    page: 1,
    pageSize: 24,
    total: 0,
    preferredPlayer: ""
  };

  function getQueryParam(name) {
    var q = window.location.search || "";
    if (q.charAt(0) === "?") q = q.substring(1);
    var parts = q.split("&");
    for (var i = 0; i < parts.length; i++) {
      var kv = parts[i].split("=");
      if (kv[0] === name && kv.length > 1) {
        return decodeURIComponent(kv[1].replace(/\+/g, " "));
      }
    }
    return "";
  }

  function showBanner(ok, text) {
    var el = document.getElementById("banner");
    el.className = "banner " + (ok ? "ok" : "err");
    el.innerHTML = escapeHtml(text);
  }

  function escapeHtml(s) {
    return String(s || "")
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;");
  }

  function xhrJson(method, url, body, cb) {
    var xhr = new XMLHttpRequest();
    xhr.open(method, url, true);
    if (body !== null) {
      xhr.setRequestHeader("Content-Type", "application/json; charset=utf-8");
    }
    xhr.onreadystatechange = function () {
      if (xhr.readyState !== 4) return;
      var parsed = null;
      try { parsed = JSON.parse(xhr.responseText); } catch (e) {}
      cb(xhr.status, parsed);
    };
    xhr.send(body !== null ? JSON.stringify(body) : null);
  }

  function renderPlayers(players) {
    var sel = document.getElementById("playerSelect");
    var current = sel.value || state.preferredPlayer;
    var html = "";
    if (!players || players.length === 0) {
      html = '<option value="">(No online character)</option>';
    } else {
      for (var i = 0; i < players.length; i++) {
        var name = players[i];
        var selected = (name === current) ? ' selected="selected"' : '';
        html += '<option value="' + escapeHtml(name) + '"' + selected + '>' + escapeHtml(name) + '</option>';
      }
    }
    sel.innerHTML = html;
  }

  function renderCategories(categories) {
    var bar = document.getElementById("sidebar");
    var html = "";
    for (var i = 0; i < categories.length; i++) {
      var c = categories[i];
      var cls = "cat-btn" + (c.name === state.category ? " active" : "");
      html += '<button type="button" class="' + cls + '" data-cat="' + escapeHtml(c.name) + '">'
        + escapeHtml(c.name)
        + '<span class="cat-count">' + c.count + '</span></button>';
    }
    bar.innerHTML = html;
    var btns = bar.getElementsByTagName("button");
    for (var j = 0; j < btns.length; j++) {
      btns[j].onclick = function () {
        state.category = this.getAttribute("data-cat");
        state.page = 1;
        loadCatalog();
      };
    }
  }

  function buyItem(templateId, amount, btn) {
    var sel = document.getElementById("playerSelect");
    var player = sel.value || state.preferredPlayer || "";
    btn.disabled = true;
    xhrJson("POST", "/api/shop/buy", { player: player, templateId: templateId, amount: amount }, function (status, data) {
      btn.disabled = false;
      if (status === 200 && data && data.ok) {
        showBanner(true, data.message || "Delivered item to inventory.");
      } else {
        showBanner(false, (data && data.message) ? data.message : ("Purchase failed (HTTP " + status + ")."));
      }
    });
  }

  function renderItems(items) {
    var host = document.getElementById("cards");
    if (!items || items.length === 0) {
      host.innerHTML = '<div class="empty">No items match the current filter.</div>';
      return;
    }
    var html = "";
    for (var i = 0; i < items.length; i++) {
      var it = items[i];
      var rarityClass = "r" + Math.max(0, Math.min(4, it.rareGrade || 0));
      var qtyLabel = it.amount > 1 ? (" x" + it.amount) : "";
      var priceLabel = it.price > 0 ? (it.price + " T") : "Free";
      html += '<div class="card">'
        + '<div class="card-title ' + rarityClass + '">' + escapeHtml(it.name) + escapeHtml(qtyLabel) + '</div>'
        + '<div class="card-sub">#' + it.templateId + ' &middot; ' + escapeHtml(it.shopCategory) + ' &middot; ' + escapeHtml(it.source) + '</div>'
        + '<div class="card-tip">' + escapeHtml(it.tooltip || "Official GF 115.02 DataCenter item.") + '</div>'
        + '<div class="card-foot">'
        + '<span class="price">' + escapeHtml(priceLabel) + '</span>'
        + '<button type="button" class="buy-btn" data-id="' + it.templateId + '" data-amt="' + it.amount + '">Claim</button>'
        + '</div></div>';
    }
    host.innerHTML = html;
    var btns = host.getElementsByTagName("button");
    for (var j = 0; j < btns.length; j++) {
      btns[j].onclick = function () {
        var id = parseInt(this.getAttribute("data-id"), 10);
        var amt = parseInt(this.getAttribute("data-amt"), 10) || 1;
        buyItem(id, amt, this);
      };
    }
  }

  function loadCatalog() {
    var url = "/api/shop/catalog?category=" + encodeURIComponent(state.category)
      + "&q=" + encodeURIComponent(state.q)
      + "&page=" + state.page
      + "&pageSize=" + state.pageSize;
    xhrJson("GET", url, null, function (status, data) {
      if (status !== 200 || !data) {
        showBanner(false, "Failed to load local shop catalog (HTTP " + status + ").");
        return;
      }
      state.total = data.total || 0;
      var totalPages = Math.max(1, Math.ceil(state.total / state.pageSize));
      if (state.page > totalPages) state.page = totalPages;
      document.getElementById("summaryText").innerHTML = "Showing " + (data.items ? data.items.length : 0)
        + " of " + state.total + " items (" + escapeHtml(state.category) + ")";
      document.getElementById("pageText").innerHTML = state.page + " / " + totalPages;
      document.getElementById("prevBtn").disabled = state.page <= 1;
      document.getElementById("nextBtn").disabled = state.page >= totalPages;
      renderPlayers(data.players || []);
      renderCategories(data.categories || []);
      renderItems(data.items || []);
    });
  }

  state.preferredPlayer = getQueryParam("player");
  document.getElementById("searchBtn").onclick = function () {
    state.q = document.getElementById("searchBox").value || "";
    state.page = 1;
    loadCatalog();
  };
  document.getElementById("searchBox").onkeydown = function (e) {
    if ((e || window.event).keyCode === 13) {
      state.q = this.value || "";
      state.page = 1;
      loadCatalog();
    }
  };
  document.getElementById("prevBtn").onclick = function () {
    if (state.page > 1) { state.page--; loadCatalog(); }
  };
  document.getElementById("nextBtn").onclick = function () {
    var totalPages = Math.max(1, Math.ceil(state.total / state.pageSize));
    if (state.page < totalPages) { state.page++; loadCatalog(); }
  };

  loadCatalog();
})();
</script>
</body>
</html>
""");
}
