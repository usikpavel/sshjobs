// Словари интерфейса дашборда: тексты лежат в i18n/ru.json и i18n/en.json.
// Ключи плоские, подстановка — {name}. Язык: сохранённый выбор в localStorage, иначе английский.
// Язык страницы передаётся серверу в запросах (параметр lang).
(function (global) {
  'use strict';

  const STORAGE_KEY = 'sshjobs.ui.lang';
  const SUPPORTED = ['en', 'ru'];
  const DEFAULT_LANG = 'en';

  let lang = DEFAULT_LANG;
  let dict = {};
  const loaded = {};

  function normalize(value) {
    return SUPPORTED.includes(value) ? value : '';
  }

  function detect() {
    try {
      return normalize(localStorage.getItem(STORAGE_KEY) || '') || DEFAULT_LANG;
    } catch {
      // Приватный режим: чтение не удалось — язык по умолчанию.
      return DEFAULT_LANG;
    }
  }

  async function load() {
    const entries = await Promise.all(SUPPORTED.map(async code => {
      const response = await fetch(`i18n/${code}.json`, { cache: 'no-cache' });
      if (!response.ok) {
        throw new Error(`i18n/${code}.json: ${response.status}`);
      }

      return [code, await response.json()];
    }));

    for (const [code, values] of entries) {
      loaded[code] = values;
    }

    setLanguage(detect(), { persist: false, notify: false });
  }

  function t(key, params) {
    const template = dict[key];
    const value = template === undefined ? key : template;
    if (!params) {
      return value;
    }

    return value.replace(/\{(\w+)\}/g, (match, name) =>
      Object.prototype.hasOwnProperty.call(params, name) ? String(params[name]) : match);
  }

  function has(key) {
    return Object.prototype.hasOwnProperty.call(dict, key);
  }

  function applyStatic(root) {
    const scope = root || document;
    for (const element of scope.querySelectorAll('[data-i18n]')) {
      element.textContent = t(element.dataset.i18n);
    }

    for (const element of scope.querySelectorAll('[data-i18n-title]')) {
      element.title = t(element.dataset.i18nTitle);
    }

    for (const element of scope.querySelectorAll('[data-i18n-aria-label]')) {
      element.setAttribute('aria-label', t(element.dataset.i18nAriaLabel));
    }

    for (const element of scope.querySelectorAll('[data-i18n-placeholder]')) {
      element.placeholder = t(element.dataset.i18nPlaceholder);
    }
  }

  function setLanguage(code, options) {
    lang = normalize(code) || DEFAULT_LANG;
    dict = loaded[lang] || {};
    document.documentElement.lang = lang;
    if (!options || options.persist !== false) {
      try {
        localStorage.setItem(STORAGE_KEY, lang);
      } catch {
        // Приватный режим: выбор не сохранится.
      }
    }

    applyStatic();
    if (!options || options.notify !== false) {
      document.dispatchEvent(new CustomEvent('i18n:changed'));
    }
  }

  function toggle() {
    setLanguage(lang === 'ru' ? 'en' : 'ru');
  }

  function locale() {
    return lang === 'ru' ? 'ru-RU' : 'en-US';
  }

  function language() {
    return lang;
  }

  const api = { load, t, has, setLanguage, toggle, applyStatic, locale, language };
  global.I18N = api;
  global.t = api.t;
})(globalThis);
