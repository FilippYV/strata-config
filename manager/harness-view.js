/* Pure builders for the manager's /harness page.
 *
 * The page asks /manager/harness for the live groups and models, then this file
 * turns one selected group into two copyable blocks:
 *   1) the `strata_engine` provider entry for OpenCode's opencode.json;
 *   2) a self-contained instruction (JSON included) for a person or an agent.
 * No DOM access here, so Node tests can cover every shape the manager sends.
 */
(function (root, factory) {
  if (typeof module === "object" && module.exports) module.exports = factory();
  else root.HarnessView = factory();
})(typeof globalThis !== "undefined" ? globalThis : this, function () {
  "use strict";

  var PROVIDER_KEY = "strata_engine";
  var OPENCODE_PATH = "%USERPROFILE%\\.config\\opencode\\opencode.json";

  function groupsOf(data) {
    return data && Array.isArray(data.groups) ? data.groups : [];
  }

  function modelsOf(data) {
    return data && Array.isArray(data.models) ? data.models : [];
  }

  function findGroup(data, groupName) {
    var groups = groupsOf(data);
    if (!groups.length) return { name: groupName || "", default: "", items: [] };
    for (var i = 0; i < groups.length; i++) {
      if (groups[i] && groups[i].name === groupName) return groups[i];
    }
    return groups[0];
  }

  function modelsInGroup(data, groupName) {
    var group = findGroup(data, groupName);
    var byId = {};
    modelsOf(data).forEach(function (m) { if (m && m.id) byId[m.id] = m; });
    var out = [];
    var seen = {};
    (group.items || []).forEach(function (id) {
      if (seen[id] || !byId[id]) return;
      seen[id] = true;
      out.push(byId[id]);
    });
    return out;
  }

  // The user ticks models in the page: keep only the ticked ones, still in group
  // order. `selectedIds == null` means "everything in the group" (old callers).
  function selectedModels(data, groupName, selectedIds) {
    var models = modelsInGroup(data, groupName);
    if (!Array.isArray(selectedIds)) return models;
    var want = {};
    selectedIds.forEach(function (id) { want[id] = true; });
    return models.filter(function (m) { return want[m.id] === true; });
  }

  function defaultModelId(data, groupName, selectedIds) {
    var group = findGroup(data, groupName);
    var models = selectedModels(data, groupName, selectedIds);
    for (var i = 0; i < models.length; i++) {
      if (models[i].id === group.default) return group.default;
    }
    return models.length ? models[0].id : "";
  }

  // Qwen4's chat template knows none/low/high/xhigh (medium is treated as high);
  // Gyro (Flash-Next) also knows medium.
  function reasoningLevels(model) {
    var id = String((model && (model.id || model.preset || model.name)) || "").toLowerCase();
    if (id.indexOf("gyro") >= 0) return ["none", "low", "medium", "high", "xhigh"];
    if (id.indexOf("qwen4") >= 0) return ["none", "low", "high", "xhigh"];
    return ["none", "low", "medium", "high", "xhigh"];
  }

  function modelEntry(model) {
    var input = ["text"];
    if (model && model.image) input.push("image");
    var variants = reasoningLevels(model).map(function (level) {
      return { id: level, body: { reasoning_effort: level } };
    });
    return {
      name: String((model && (model.name || model.id)) || ""),
      capabilities: {
        tools: true,
        input: input,
        output: ["text"],
        reasoning: { supported: true }
      },
      variants: variants,
      limit: {
        context: Number(model && model.context) > 0 ? Number(model.context) : 0,
        output: 8192
      }
    };
  }

  function publicPort(data) {
    var n = Number(data && data.public_port);
    return n > 0 ? n : 8080;
  }

  // User-entered host/IP from the /harness page. Empty means "use the manager's
  // default". Accepts "100.112.148.4", "100.112.148.4:8080", "server" or a full
  // "http://host:port/v1" URL and always yields a base URL ending in /v1.
  function baseUrl(data, host) {
    var h = String(host == null ? "" : host).trim();
    if (h) {
      if (h.indexOf("://") >= 0) {
        h = h.replace(/\/+$/, "");
        return /\/v1$/i.test(h) ? h : h + "/v1";
      }
      h = h.replace(/\/+$/, "");
      if (h && !/:\d+$/.test(h)) h += ":" + publicPort(data);
      if (h) return "http://" + h + "/v1";
    }
    if (data && typeof data.base_url === "string" && data.base_url) return data.base_url;
    return "http://localhost:" + publicPort(data) + "/v1";
  }

  function buildProvider(data, groupName, selectedIds, host) {
    var port = publicPort(data);
    var models = {};
    selectedModels(data, groupName, selectedIds).forEach(function (m) {
      models[m.id] = modelEntry(m);
    });
    return {
      name: "Strata manager (" + port + ") - Qwen4 / Gyro-M",
      package: "aisdk:@ai-sdk/openai-compatible",
      settings: {
        apiKey: String((data && data.api_key) || ""),
        baseURL: baseUrl(data, host)
      },
      compatibility: {
        reasoningField: "reasoning_content",
        maxTokensField: "max_tokens"
      },
      models: models
    };
  }

  function buildProviderJson(data, groupName, selectedIds, host) {
    var entry = {};
    entry[PROVIDER_KEY] = buildProvider(data, groupName, selectedIds, host);
    return JSON.stringify(entry, null, 2) + "\n";
  }

  function ctxLabel(tokens) {
    var n = Number(tokens) || 0;
    if (n <= 0) return "?";
    if (n >= 1048576 && n % 1048576 === 0) return (n / 1048576) + "M";
    if (n >= 1048576) return (n / 1048576).toFixed(1).replace(/\.0$/, "") + "M";
    return Math.round(n / 1024) + "K";
  }

  function buildInstructions(data, groupName, selectedIds, host) {
    var group = findGroup(data, groupName);
    var models = selectedModels(data, group.name, selectedIds);
    var def = defaultModelId(data, group.name, selectedIds);
    var json = buildProviderJson(data, group.name, selectedIds, host).replace(/\n$/, "");
    var lines = [];
    lines.push("Задача: добавить модели группы «" + (group.name || "—") + "» Strata Manager в harness OpenCode.");
    lines.push("");
    lines.push("Конфиг OpenCode: " + OPENCODE_PATH);
    lines.push("(обычно C:\\Users\\<пользователь>\\.config\\opencode\\opencode.json)");
    lines.push("");
    lines.push("Шаги:");
    lines.push("1. Сделай резервную копию opencode.json с меткой времени.");
    lines.push("2. В объекте providers найди провайдер \"" + PROVIDER_KEY + "\" и замени его целиком на блок ниже");
    lines.push("   (если провайдера нет — добавь его в providers). Остальные провайдеры, mcp и");
    lines.push("   instructions не трогай; файл должен остаться валидным JSON.");
    lines.push("3. Сохрани файл и перезапусти OpenCode (или перечитай конфиг).");
    lines.push("4. Проверка (PowerShell):");
    lines.push("   (Get-Content \"$env:USERPROFILE\\.config\\opencode\\opencode.json\" -Raw | ConvertFrom-Json).providers." + PROVIDER_KEY + ".models.PSObject.Properties.Name");
    lines.push("   Ожидаемые ключи моделей:");
    if (models.length) {
      models.forEach(function (m) { lines.push("   - " + m.id); });
    } else {
      lines.push("   - (ничего не выбрано)");
    }
    lines.push("5. В OpenCode выбери провайдер \"" + PROVIDER_KEY + "\" и нужную модель; например,");
    lines.push("   модель по умолчанию: strata_engine/" + (def || "<id>") + "#high");
    lines.push("   Переключение модели автоматически перезапускает движок через менеджер");
    lines.push("   (свап ~1–3 мин); baseURL — " + baseUrl(data, host) + ".");
    lines.push("");
    lines.push("Модели для импорта (" + models.length + " из группы «" + (group.name || "—") + "»):");
    if (models.length) {
      models.forEach(function (m) {
        var note = ctxLabel(m.context) + (m.image ? ", vision" : ", текст");
        lines.push("- " + m.id + " — " + (m.name || m.id) + " (" + note + ")");
      });
    } else {
      lines.push("- (ничего не выбрано)");
    }
    lines.push("По умолчанию: " + (def || "—") + ".");
    lines.push("");
    lines.push("Подсказки:");
    lines.push("- Ключи моделей — это id из router.json (псевдо-id менеджера), а не canonical id движка:");
    lines.push("  менеджер сам подставит canonical в запрос.");
    lines.push("- reasoning_effort: Qwen4 — none / low / high / xhigh (medium трактуется как high);");
    lines.push("  Gyro — none / low / medium / high / xhigh. Вариант пишется через #: strata_engine/<id>#high.");
    lines.push("- Картинки принимают только модели с «vision» в списке выше.");
    lines.push("- apiKey уже в блоке (тот же ключ, что в G:\\strata\\api-key.txt).");
    lines.push("- Если модели или группы изменились, нажми Reload config на /dash и обнови /harness.");
    lines.push("");
    lines.push("Блок для providers." + PROVIDER_KEY + ":");
    lines.push("");
    lines.push(json);
    return lines.join("\n") + "\n";
  }

  return {
    PROVIDER_KEY: PROVIDER_KEY,
    findGroup: findGroup,
    modelsInGroup: modelsInGroup,
    selectedModels: selectedModels,
    defaultModelId: defaultModelId,
    reasoningLevels: reasoningLevels,
    ctxLabel: ctxLabel,
    baseUrl: baseUrl,
    buildProvider: buildProvider,
    buildProviderJson: buildProviderJson,
    buildInstructions: buildInstructions
  };
});
