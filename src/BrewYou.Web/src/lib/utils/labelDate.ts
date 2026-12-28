import type { BatchDetailDto } from '$lib/types/api';

type BatchLabelDateSource = Pick<BatchDetailDto, 'completedAt' | 'brewDate' | 'stageHistory'>;

/**
 * Resolves the date displayed on printable bottle labels for a batch.
 * Prefers when the batch was finished (bottled/kegged/completed), falling back
 * to the Package stage timestamp and finally the brew date if still in progress.
 */
export function resolveBatchLabelDate(batch: BatchLabelDateSource | null | undefined): Date | null {
	if (!batch) return null;

	const packageStage = batch.stageHistory?.find((s) => s.stage === 'Package');
	const candidates = [
		batch.completedAt,
		packageStage?.completedAt,
		packageStage?.startedAt,
		batch.brewDate
	];

	for (const raw of candidates) {
		if (!raw) continue;
		const parsed = new Date(raw);
		if (!Number.isNaN(parsed.getTime())) {
			return parsed;
		}
	}

	return null;
}

export function formatBatchLabelDate(
	batch: BatchLabelDateSource | null | undefined,
	locales?: Intl.LocalesArgument
): string {
	const date = resolveBatchLabelDate(batch);
	return date ? date.toLocaleDateString(locales) : '';
}
