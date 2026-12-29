import type { BatchSummaryDto } from '$lib/types/api';
import type { BrewStage as UiBrewStage } from '$lib/components/brewery/BrewStageTracker.svelte';

export type BatchCardMetricTone = 'amber' | 'neutral' | 'emerald' | 'cyan';

export interface BatchCardMetric {
	id: string;
	label: string;
	value: string;
	subValue?: string | null;
	tone: BatchCardMetricTone;
	testId?: string;
}

export interface BatchCardFooter {
	equipmentLabel: string | null;
	packagingBadge?: string | null;
	sensorName: string | null;
	durationLabel: string;
}

export interface BatchCardViewModel {
	metrics: [BatchCardMetric, BatchCardMetric, BatchCardMetric, BatchCardMetric];
	footer: BatchCardFooter;
	stages: UiBrewStage[];
}

export interface BatchCardFormatterDeps {
	t: (key: string, params?: Record<string, string | number>) => string;
	formatNumber: (value: number | null | undefined, decimals?: number) => string;
	formatTemperature: (celsius: number | null | undefined, decimals?: number) => string;
	formatVolume: (liters: number | null | undefined, decimals?: number) => string;
	formatGravity: (sg: number | null | undefined, decimals?: number) => string;
}

const STAGE_ORDER = ['Mash', 'Boil', 'Ferment', 'Condition', 'Package'] as const;

export function buildBatchCardStages(
	batch: BatchSummaryDto,
	t: BatchCardFormatterDeps['t']
): UiBrewStage[] {
	const hasFermenter = Boolean(batch.fermenterId);
	const stages: UiBrewStage[] = [
		{
			id: 'mash',
			label: t('batches.stages.mash'),
			status: 'pending',
			equipmentSubtype: batch.mashTunSubtype ?? batch.boilerSubtype ?? 'AllInOne',
			fillPercent: 75,
			equipmentName: batch.mashTunName ?? batch.boilerName ?? undefined
		},
		{
			id: 'boil',
			label: t('batches.stages.boil'),
			status: 'pending',
			equipmentSubtype: batch.boilerSubtype ?? 'Pan',
			fillPercent: 85,
			equipmentName: batch.boilerName ?? undefined
		},
		{
			id: 'ferment',
			label: t('batches.stages.ferment'),
			status: 'pending',
			equipmentSubtype: batch.fermenterSubtype ?? 'ConicalFermenter',
			fillPercent: hasFermenter ? 80 : 0,
			equipmentName: batch.fermenterName ?? undefined
		},
		{
			id: 'condition',
			label: t('batches.stages.condition'),
			status: 'pending',
			equipmentSubtype: batch.fermenterSubtype ?? 'Carboy',
			fillPercent: hasFermenter ? 80 : 0,
			equipmentName: batch.fermenterName ?? undefined
		},
		{
			id: 'package',
			label: t('batches.stages.package'),
			status: 'pending',
			equipmentSubtype: batch.packagingVesselSubtype ?? 'Bottle',
			fillPercent: 90,
			equipmentName: batch.packagingVesselName ?? undefined
		}
	];

	if (batch.status === 'Completed' || batch.status === 'Archived') {
		return stages.map((stg) => ({ ...stg, status: 'completed' }));
	}

	if (batch.status === 'Planned') {
		return stages;
	}

	const currentIdx = STAGE_ORDER.findIndex(
		(s) => s.toLowerCase() === batch.currentStage.toLowerCase()
	);

	return stages.map((stg, idx) => {
		if (idx < currentIdx) return { ...stg, status: 'completed' };
		if (idx === currentIdx) return { ...stg, status: 'in_progress' };
		return stg;
	});
}

function formatCompletedDuration(days: number, t: BatchCardFormatterDeps['t']): string {
	if (days <= 0) return t('batches.card.completed_same_day');
	if (days === 1) return t('batches.card.completed_in_one_day');
	return t('batches.card.completed_in_days', { days });
}

function calculateApparentAttenuation(
	og: number | null | undefined,
	fg: number | null | undefined
): number | null {
	if (og == null || fg == null || og <= 1.0 || fg > og) {
		return null;
	}
	return ((og - fg) / (og - 1.0)) * 100;
}

export function buildBatchCardViewModel(
	batch: BatchSummaryDto,
	deps: BatchCardFormatterDeps
): BatchCardViewModel {
	const { t, formatNumber, formatTemperature, formatVolume, formatGravity } = deps;
	const stages = buildBatchCardStages(batch, t);

	// 1. Finished (Completed or Archived)
	if (batch.status === 'Completed' || batch.status === 'Archived') {
		const finalAbv = batch.alcoholByVolume ?? batch.targetAbv;
		const finalFg = batch.measuredFg ?? batch.currentGravity ?? batch.targetFg;
		const effectiveOg = batch.measuredOg ?? batch.targetOg;
		const packagedVol =
			batch.measuredPackagedVolumeLiters ??
			batch.measuredBatchSizeLiters ??
			batch.targetBatchSizeLiters;

		const hasPackagingVessel = Boolean(batch.packagingVesselName);

		return {
			stages,
			metrics: [
				{
					id: 'final-abv',
					label: t('batches.card.final_abv'),
					value: finalAbv != null ? `${formatNumber(finalAbv, 2)}%` : '—',
					tone: 'amber'
				},
				{
					id: 'final-fg',
					label: t('batches.card.final_fg'),
					value: finalFg != null ? formatGravity(finalFg) : '—',
					subValue:
						effectiveOg != null
							? t('batches.card.og_sub', { og: formatGravity(effectiveOg) })
							: null,
					tone: 'neutral'
				},
				{
					id: 'bitterness',
					label: t('batches.card.bitterness'),
					value: batch.targetIbu != null ? `${formatNumber(batch.targetIbu, 0)} IBU` : '—',
					tone: 'emerald'
				},
				{
					id: 'packaged-vol',
					label: t('batches.card.packaged_vol'),
					value: packagedVol != null ? formatVolume(packagedVol, 1) : '—',
					subValue:
						batch.brewhouseEfficiency != null
							? t('batches.card.efficiency_sub', {
									efficiency: formatNumber(batch.brewhouseEfficiency, 0)
								})
							: null,
					tone: 'neutral'
				}
			],
			footer: {
				equipmentLabel: batch.packagingVesselName || t('batches.workspace.bottled_cellared_option'),
				packagingBadge: hasPackagingVessel
					? t('batches.card.kegged_badge')
					: t('batches.card.bottled_badge'),
				sensorName: null,
				durationLabel: formatCompletedDuration(batch.daysActive, t)
			}
		};
	}

	// 2. Planned
	if (batch.status === 'Planned') {
		return {
			stages,
			metrics: [
				{
					id: 'target-abv',
					label: t('batches.target_abv'),
					value: batch.targetAbv != null ? `${formatNumber(batch.targetAbv, 2)}%` : '—',
					tone: 'amber'
				},
				{
					id: 'target-og-fg',
					label: t('batches.card.target_og_fg'),
					value: `${formatGravity(batch.targetOg)} → ${formatGravity(batch.targetFg)}`,
					tone: 'neutral'
				},
				{
					id: 'bitterness',
					label: t('batches.card.bitterness'),
					value: batch.targetIbu != null ? `${formatNumber(batch.targetIbu, 0)} IBU` : '—',
					tone: 'emerald'
				},
				{
					id: 'target-vol',
					label: t('batches.card.target_vol'),
					value: formatVolume(batch.targetBatchSizeLiters, 1),
					tone: 'neutral'
				}
			],
			footer: {
				equipmentLabel: batch.boilerName ?? batch.mashTunName ?? null,
				sensorName: null,
				durationLabel: t('batches.card.brew_date_label', { date: batch.brewDate })
			}
		};
	}

	// 3. Mash
	if (batch.currentStage === 'Mash') {
		const hasMashSteps = batch.mashStepsTotal != null && batch.mashStepsTotal > 0;
		const completedSteps = batch.mashStepsCompleted ?? 0;
		const activeStepNumber = hasMashSteps ? Math.min(completedSteps + 1, batch.mashStepsTotal!) : 0;
		const mashProgressValue = hasMashSteps
			? batch.activeMashStepTargetTempC != null
				? `${activeStepNumber}/${batch.mashStepsTotal} • ${formatTemperature(batch.activeMashStepTargetTempC)}`
				: `${completedSteps}/${batch.mashStepsTotal}`
			: batch.targetAbv != null
				? `${formatNumber(batch.targetAbv, 2)}%`
				: '—';

		const preBoilVol =
			batch.measuredPreBoilVolumeLiters ??
			batch.targetPreBoilVolumeLiters ??
			batch.targetBatchSizeLiters;

		return {
			stages,
			metrics: [
				{
					id: 'mash-rest',
					label: hasMashSteps ? t('batches.card.mash_rest') : t('batches.target_abv'),
					value: mashProgressValue,
					tone: 'amber'
				},
				{
					id: 'pre-boil-sg',
					label:
						batch.measuredPreBoilGravity != null
							? t('batches.card.pre_boil_sg')
							: t('batches.telemetry.target_og'),
					value: formatGravity(batch.measuredPreBoilGravity ?? batch.targetOg),
					subValue:
						batch.measuredPreBoilGravity != null
							? t('batches.card.target_og_sub', { og: formatGravity(batch.targetOg) })
							: null,
					tone: 'neutral'
				},
				{
					id: 'pre-boil-vol',
					label: t('batches.card.pre_boil_vol'),
					value: formatVolume(preBoilVol, 1),
					subValue:
						batch.measuredPreBoilVolumeLiters != null
							? t('batches.card.measured_hint')
							: t('batches.card.planned_hint'),
					tone: 'emerald'
				},
				{
					id: 'mash-temp',
					label: t('batches.card.mash_temp'),
					value: batch.vesselTempC != null ? formatTemperature(batch.vesselTempC) : '—',
					tone: 'cyan',
					testId: 'batch-card-vessel-temp'
				}
			],
			footer: {
				equipmentLabel: batch.mashTunName ?? batch.boilerName ?? t('batches.card.manual_mash'),
				sensorName: batch.activeStageSensorName ?? null,
				durationLabel:
					batch.daysActive <= 0
						? t('batches.card.brew_day')
						: t('batches.days_active', { days: batch.daysActive })
			}
		};
	}

	// 4. Boil
	if (batch.currentStage === 'Boil') {
		let boilIbuValue = '—';
		if (batch.boilTimeMinutes != null && batch.targetIbu != null) {
			boilIbuValue = `${batch.boilTimeMinutes}m • ${formatNumber(batch.targetIbu, 0)} IBU`;
		} else if (batch.boilTimeMinutes != null) {
			boilIbuValue = `${batch.boilTimeMinutes} min`;
		} else if (batch.targetIbu != null) {
			boilIbuValue = `${formatNumber(batch.targetIbu, 0)} IBU`;
		}

		const postBoilVol =
			batch.measuredPostBoilVolumeLiters ??
			batch.targetPostBoilVolumeLiters ??
			batch.targetBatchSizeLiters;

		return {
			stages,
			metrics: [
				{
					id: 'boil-ibu',
					label: t('batches.card.boil_and_ibu'),
					value: boilIbuValue,
					tone: 'amber'
				},
				{
					id: 'boil-og',
					label:
						batch.measuredOg != null ? t('batches.measured_og') : t('batches.telemetry.target_og'),
					value: formatGravity(batch.measuredOg ?? batch.targetOg),
					subValue:
						batch.measuredPreBoilGravity != null
							? t('batches.card.pre_boil_sub', {
									sg: formatGravity(batch.measuredPreBoilGravity)
								})
							: null,
					tone: 'neutral'
				},
				{
					id: 'post-boil-vol',
					label: t('batches.card.post_boil_vol'),
					value: formatVolume(postBoilVol, 1),
					subValue:
						batch.measuredPostBoilVolumeLiters != null
							? t('batches.card.measured_hint')
							: t('batches.card.target_hint'),
					tone: 'emerald'
				},
				{
					id: 'kettle-temp',
					label: t('batches.card.kettle_temp'),
					value: batch.vesselTempC != null ? formatTemperature(batch.vesselTempC) : '—',
					tone: 'cyan',
					testId: 'batch-card-vessel-temp'
				}
			],
			footer: {
				equipmentLabel: batch.boilerName ?? t('batches.card.manual_kettle'),
				sensorName: batch.activeStageSensorName ?? null,
				durationLabel:
					batch.daysActive <= 0
						? t('batches.card.brew_day')
						: t('batches.days_active', { days: batch.daysActive })
			}
		};
	}

	// 5. Condition
	if (batch.currentStage === 'Condition') {
		const abv = batch.alcoholByVolume ?? batch.targetAbv;
		const effectiveOg = batch.measuredOg ?? batch.targetOg;
		const condGravity = batch.measuredFg ?? batch.currentGravity ?? effectiveOg;
		const attenuation = calculateApparentAttenuation(
			effectiveOg,
			batch.measuredFg ?? batch.currentGravity
		);

		return {
			stages,
			metrics: [
				{
					id: 'cond-abv',
					label:
						batch.alcoholByVolume != null
							? t('batches.workspace.current_abv')
							: t('batches.target_abv'),
					value: abv != null ? `${formatNumber(abv, 2)}%` : '—',
					tone: 'amber'
				},
				{
					id: 'cond-gravity',
					label: batch.measuredFg != null ? t('batches.measured_fg') : t('batches.current_gravity'),
					value: formatGravity(condGravity),
					subValue: t('batches.card.og_sub', { og: formatGravity(effectiveOg) }),
					tone: 'neutral'
				},
				attenuation != null
					? {
							id: 'cond-attenuation',
							label: t('batches.card.attenuation'),
							value: `${formatNumber(attenuation, 0)}%`,
							subValue: t('batches.card.apparent_hint'),
							tone: 'emerald'
						}
					: {
							id: 'cond-vol',
							label: t('batches.volume'),
							value: formatVolume(batch.measuredBatchSizeLiters ?? batch.targetBatchSizeLiters, 1),
							tone: 'emerald'
						},
				{
					id: 'cellar-temp',
					label: t('batches.card.cellar_temp'),
					value: batch.vesselTempC != null ? formatTemperature(batch.vesselTempC) : '—',
					tone: 'cyan',
					testId: 'batch-card-vessel-temp'
				}
			],
			footer: {
				equipmentLabel: batch.fermenterName || t('batches.workspace.no_fermenter_assigned'),
				sensorName: batch.fermentationSensorName ?? null,
				durationLabel: t('batches.days_active', { days: batch.daysActive })
			}
		};
	}

	// 6. Ferment (default active cellar stage)
	const fermentAbv = batch.alcoholByVolume ?? batch.targetAbv;
	return {
		stages,
		metrics: [
			{
				id: 'ferm-abv',
				label:
					batch.alcoholByVolume != null
						? t('batches.workspace.current_abv')
						: t('batches.target_abv'),
				value: fermentAbv != null ? `${formatNumber(fermentAbv, 2)}%` : '—',
				tone: 'amber'
			},
			{
				id: 'ferm-og',
				label:
					batch.measuredOg != null ? t('batches.measured_og') : t('batches.telemetry.target_og'),
				value: formatGravity(batch.measuredOg ?? batch.targetOg),
				tone: 'neutral'
			},
			{
				id: 'ferm-gravity',
				label: t('batches.current_gravity'),
				value: formatGravity(batch.currentGravity ?? batch.measuredOg ?? batch.targetOg),
				subValue: t('batches.card.target_fg_sub', { fg: formatGravity(batch.targetFg) }),
				tone: 'emerald'
			},
			{
				id: 'ferm-temp',
				label: t('batches.vessel_temp'),
				value: batch.vesselTempC != null ? formatTemperature(batch.vesselTempC) : '—',
				tone: 'cyan',
				testId: 'batch-card-vessel-temp'
			}
		],
		footer: {
			equipmentLabel: batch.fermenterName || t('batches.workspace.no_fermenter_assigned'),
			sensorName: batch.fermentationSensorName ?? null,
			durationLabel: t('batches.days_active', { days: batch.daysActive })
		}
	};
}
