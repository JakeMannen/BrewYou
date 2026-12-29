import { describe, expect, it } from 'vitest';
import { i18n, t } from '$lib/i18n/index.svelte';
import { formatNumber } from '$lib/utils/formatNumber';
import { formatGravity, formatTemperature, formatVolume } from '$lib/stores/settings.svelte';
import type { BatchSummaryDto } from '$lib/types/api';
import { buildBatchCardViewModel, type BatchCardFormatterDeps } from './batchCardDisplay';

function makeDeps(locale: 'en' | 'sv' = 'en'): BatchCardFormatterDeps {
	i18n.setLocale(locale);
	return {
		t,
		formatNumber,
		formatTemperature: (c, d = 1) => formatTemperature(c, 'Celsius', d),
		formatVolume: (l, d = 1) => formatVolume(l, 'Liters', d),
		formatGravity: (sg, d = 3) => formatGravity(sg, 'SpecificGravity', d)
	};
}

function makeBatch(overrides: Partial<BatchSummaryDto> = {}): BatchSummaryDto {
	return {
		id: 'batch-1',
		batchCode: 'B-2026-12-15-01',
		name: 'Simcoe Pine Bomb',
		beerStyle: 'West Coast IPA',
		status: 'Fermenting',
		currentStage: 'Ferment',
		brewDate: '2026-12-15',
		daysActive: 6,
		targetOg: 1.056,
		measuredOg: 1.055,
		currentGravity: 1.02,
		targetFg: 1.011,
		measuredFg: null,
		alcoholByVolume: 4.62,
		colorSrm: 8.5,
		vesselTempC: 19.4,
		fermenterId: 'ferm-1',
		fermenterName: 'SS Conical 30L',
		fermenterSubtype: 'ConicalFermenter',
		fermentationSensorId: 'sensor-1',
		fermentationSensorName: 'iSpindel Blue',
		boilerId: 'boiler-1',
		boilerName: 'Grainfather G30',
		boilerSubtype: 'AllInOne',
		mashTunId: 'boiler-1',
		mashTunName: 'Grainfather G30',
		mashTunSubtype: 'AllInOne',
		targetBatchSizeLiters: 20,
		measuredBatchSizeLiters: 20,
		targetAbv: 5.8,
		targetIbu: 42,
		boilTimeMinutes: 60,
		brewhouseEfficiency: 76.2,
		targetPreBoilVolumeLiters: 25.5,
		measuredPreBoilVolumeLiters: null,
		measuredPreBoilGravity: null,
		targetPostBoilVolumeLiters: 21.5,
		measuredPostBoilVolumeLiters: null,
		measuredPackagedVolumeLiters: null,
		mashStepsCompleted: 0,
		mashStepsTotal: 2,
		activeMashStepTargetTempC: 65.0,
		activeStageSensorName: null,
		createdAt: '2026-12-15T08:00:00Z',
		updatedAt: '2026-12-21T08:00:00Z',
		...overrides
	};
}

describe('buildBatchCardViewModel', () => {
	it('renders mash progress, pre-boil metrics, mash temp, and mash vessel during Mash', () => {
		const vm = buildBatchCardViewModel(
			makeBatch({
				status: 'Brewing',
				currentStage: 'Mash',
				daysActive: 0,
				vesselTempC: 65.2,
				fermenterId: null,
				fermenterName: null,
				activeStageSensorName: 'Mash Probe',
				measuredPreBoilGravity: 1.046
			}),
			makeDeps('en')
		);

		expect(vm.metrics.map((m) => m.label)).toEqual([
			'Mash Rest',
			'Pre-Boil SG',
			'Pre-Boil Vol',
			'Mash Temp'
		]);
		expect(vm.metrics[0].value).toContain('1/2');
		expect(vm.metrics[0].value).toContain('65.0 °C');
		expect(vm.metrics[3].testId).toBe('batch-card-vessel-temp');
		expect(vm.footer.equipmentLabel).toBe('Grainfather G30');
		expect(vm.footer.sensorName).toBe('Mash Probe');
		expect(vm.footer.durationLabel).toBe('Brew day');
		expect(vm.stages[0].status).toBe('in_progress');
	});

	it('renders boil duration/IBU, OG, post-boil volume, kettle temp, and boiler during Boil', () => {
		const vm = buildBatchCardViewModel(
			makeBatch({
				status: 'Brewing',
				currentStage: 'Boil',
				daysActive: 0,
				vesselTempC: 99.8,
				measuredOg: null,
				fermenterId: null,
				fermenterName: null
			}),
			makeDeps('en')
		);

		expect(vm.metrics.map((m) => m.label)).toEqual([
			'Boil & IBU',
			'Target OG',
			'Post-Boil Vol',
			'Kettle Temp'
		]);
		expect(vm.metrics[0].value).toBe('60m • 42 IBU');
		expect(vm.footer.equipmentLabel).toBe('Grainfather G30');
		expect(vm.footer.equipmentLabel).not.toContain('Fermenter');
		expect(vm.stages[0].status).toBe('completed');
		expect(vm.stages[1].status).toBe('in_progress');
	});

	it('renders fermentation metrics, fermenter, and sensor badge during Ferment', () => {
		const vm = buildBatchCardViewModel(makeBatch(), makeDeps('en'));

		expect(vm.metrics.map((m) => m.label)).toEqual([
			'Current ABV',
			'Measured OG',
			'Current Gravity',
			'Vessel Temp'
		]);
		expect(vm.metrics[2].subValue).toContain('1.011');
		expect(vm.footer.equipmentLabel).toBe('SS Conical 30L');
		expect(vm.footer.sensorName).toBe('iSpindel Blue');
		expect(vm.footer.durationLabel).toBe('6 days active');
	});

	it('renders apparent attenuation and cellar temp during Condition', () => {
		const vm = buildBatchCardViewModel(
			makeBatch({
				status: 'Conditioning',
				currentStage: 'Condition',
				daysActive: 12,
				measuredFg: 1.011,
				currentGravity: 1.011,
				alcoholByVolume: 5.78,
				vesselTempC: 2.1
			}),
			makeDeps('en')
		);

		expect(vm.metrics.map((m) => m.label)).toEqual([
			'Current ABV',
			'Measured FG',
			'Attenuation',
			'Cellar Temp'
		]);
		expect(vm.metrics[2].value).toBe('80%');
		expect(vm.metrics[3].value).toBe('2.1 °C');
		expect(vm.footer.durationLabel).toBe('12 days active');
	});

	it('hides live telemetry and fermenter warning on Completed kegged batch and shows brew-to-package duration', () => {
		const vm = buildBatchCardViewModel(
			makeBatch({
				status: 'Completed',
				currentStage: 'Package',
				daysActive: 14,
				fermenterId: null,
				fermenterName: null,
				fermentationSensorId: 'sensor-1',
				fermentationSensorName: 'iSpindel Blue',
				measuredFg: 1.011,
				alcoholByVolume: 5.78,
				vesselTempC: 19.4,
				packagingVesselId: 'keg-2',
				packagingVesselName: 'Corny Keg #2',
				packagingVesselSubtype: 'Cornelius',
				measuredPackagedVolumeLiters: 19.0
			}),
			makeDeps('en')
		);

		expect(vm.metrics.map((m) => m.label)).toEqual([
			'Final ABV',
			'Final Gravity',
			'Bitterness',
			'Packaged Vol'
		]);
		expect(vm.metrics.some((m) => m.testId === 'batch-card-vessel-temp')).toBe(false);
		expect(vm.footer.equipmentLabel).toBe('Corny Keg #2');
		expect(vm.footer.packagingBadge).toBe('Kegged');
		expect(vm.footer.sensorName).toBeNull();
		expect(vm.footer.durationLabel).toBe('Completed in 14 days');
		expect(vm.stages.every((s) => s.status === 'completed')).toBe(true);
		expect(vm.stages[4].equipmentSubtype).toBe('Cornelius');
	});

	it('shows Bottled destination and Swedish completed duration when packaged without a keg vessel', () => {
		const vm = buildBatchCardViewModel(
			makeBatch({
				status: 'Completed',
				currentStage: 'Package',
				daysActive: 14,
				fermenterId: null,
				fermenterName: null,
				packagingVesselId: null,
				packagingVesselName: null,
				packagingVesselSubtype: null
			}),
			makeDeps('sv')
		);

		expect(vm.footer.equipmentLabel).not.toBe(t('batches.workspace.no_fermenter_assigned'));
		expect(vm.footer.packagingBadge).toBe('Flaskad');
		expect(vm.footer.sensorName).toBeNull();
		expect(vm.footer.durationLabel).toBe('Färdig på 14 dagar');
		expect(vm.stages[4].equipmentSubtype).toBe('Bottle');
	});

	it('handles same-day and 1-day completed batches cleanly', () => {
		const sameDay = buildBatchCardViewModel(
			makeBatch({ status: 'Completed', currentStage: 'Package', daysActive: 0 }),
			makeDeps('en')
		);
		expect(sameDay.footer.durationLabel).toBe('Completed same day');

		const oneDay = buildBatchCardViewModel(
			makeBatch({ status: 'Completed', currentStage: 'Package', daysActive: 1 }),
			makeDeps('en')
		);
		expect(oneDay.footer.durationLabel).toBe('Completed in 1 day');
	});

	it('renders recipe target specs and brew date for Planned batches', () => {
		const vm = buildBatchCardViewModel(
			makeBatch({
				status: 'Planned',
				currentStage: 'Mash',
				daysActive: 0,
				brewDate: '2027-01-04',
				fermenterId: null,
				fermenterName: null
			}),
			makeDeps('en')
		);

		expect(vm.metrics.map((m) => m.label)).toEqual([
			'Est. ABV',
			'Target OG → FG',
			'Bitterness',
			'Target Vol'
		]);
		expect(vm.footer.equipmentLabel).toBe('Grainfather G30');
		expect(vm.footer.sensorName).toBeNull();
		expect(vm.footer.durationLabel).toBe('Brew Date: 2027-01-04');
		expect(vm.stages.every((s) => s.status === 'pending')).toBe(true);
	});
});
