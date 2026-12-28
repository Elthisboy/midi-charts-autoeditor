import { defineConfig } from 'astro/config';
import starlight from '@astrojs/starlight';
import csp from './scripts/csp.mjs';

const g = (es, en, items) => ({ label: es, translations: { en }, items: items.map((s) => `docs/${s}`) });

export default defineConfig({
  site: 'https://elthisboy.github.io',
  base: '/midi-charts-autoeditor',
  trailingSlash: 'always',
  integrations: [
    starlight({
      title: 'Midi Charts AutoEditor',
      logo: { src: './src/assets/icono.png', alt: '' },
      favicon: '/favicon.png',
      defaultLocale: 'root',
      locales: { root: { label: 'Español', lang: 'es' }, en: { label: 'English', lang: 'en' } },
      customCss: ['@fontsource-variable/rubik', './src/styles/docs.css'],
      expressiveCode: false,
      credits: false,
      disable404Route: false,
      sidebar: [
        g('Empezar', 'Get started', ['introduccion', 'instalar', 'primera-cancion', 'desde-enlace', 'problemas']),
        g('Voces', 'Vocals', ['voces', 'letra', 'armonias', 'duetos', 'ultrastar']),
        g('Instrumentos y audio', 'Instruments and audio', ['instrumentos', 'audio', 'revisar', 'exportar', 'varias-canciones']),
        g('IA', 'AI', ['ia-instalar', 'ia-voz', 'ia-instrumentos', 'lipsync']),
        g('Referencia', 'Reference', ['atajos', 'ajustes', 'novedades', 'licencias', 'privacidad']),
      ],
    }),
    csp(),
  ],
});
