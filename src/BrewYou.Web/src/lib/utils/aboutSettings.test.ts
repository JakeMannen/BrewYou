import { describe, it, expect } from 'vitest';
import fs from 'fs';
import path from 'path';
import en from '$lib/i18n/locales/en.json';
import sv from '$lib/i18n/locales/sv.json';
import de from '$lib/i18n/locales/de.json';
import fr from '$lib/i18n/locales/fr.json';
import es from '$lib/i18n/locales/es.json';

describe('Settings About Tab & Version Info', () => {
	it('ensures all 5 locales define settings.tabs.about and settings.about keys with 100% parity', () => {
		const locales = [en, sv, de, fr, es];
		const aboutKeys = [
			'title',
			'desc',
			'version_label',
			'version_loading',
			'version_unknown',
			'license_label',
			'license_value'
		] as const;

		for (const loc of locales) {
			expect(loc.settings.tabs.about).toBeDefined();
			expect(loc.settings.tabs.about.length).toBeGreaterThan(0);

			for (const key of aboutKeys) {
				const value = (loc.settings.about as Record<string, string>)[key];
				expect(value).toBeDefined();
				expect(typeof value).toBe('string');
				expect(value.length).toBeGreaterThan(0);
			}
		}

		expect(en.settings.tabs.about).toBe('About');
		expect(sv.settings.tabs.about).toBe('Om');
	});

	it('wires the About tab and installed version display into the Settings page', () => {
		const settingsPagePath = path.resolve(__dirname, '../../routes/settings/+page.svelte');
		const content = fs.readFileSync(settingsPagePath, 'utf8');

		expect(content).toContain('data-testid="tab-btn-about"');
		expect(content).toContain('id="panel-about"');
		expect(content).toContain('data-testid="about-installed-version"');
		expect(content).toContain('api.system');
	});
});
