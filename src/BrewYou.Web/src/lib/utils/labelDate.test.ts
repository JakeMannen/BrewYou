import { describe, it, expect } from 'vitest';
import { formatBatchLabelDate, resolveBatchLabelDate } from './labelDate';

describe('resolveBatchLabelDate & formatBatchLabelDate', () => {
	it('prefers completedAt when the batch is finished (bottled/kegged)', () => {
		const date = resolveBatchLabelDate({
			brewDate: '2026-10-01',
			completedAt: '2026-10-21T15:30:00Z',
			stageHistory: [
				{
					id: 'sh-1',
					batchId: 'b-1',
					stage: 'Package',
					status: 'Completed',
					startedAt: '2026-10-20T10:00:00Z',
					completedAt: '2026-10-20T12:00:00Z'
				}
			]
		});

		expect(date).not.toBeNull();
		expect(date!.toISOString()).toBe('2026-10-21T15:30:00.000Z');
	});

	it('falls back to Package stage completedAt when batch completedAt is null', () => {
		const date = resolveBatchLabelDate({
			brewDate: '2026-10-01',
			completedAt: null,
			stageHistory: [
				{
					id: 'sh-1',
					batchId: 'b-1',
					stage: 'Package',
					status: 'Completed',
					startedAt: '2026-10-19T10:00:00Z',
					completedAt: '2026-10-20T12:00:00Z'
				}
			]
		});

		expect(date).not.toBeNull();
		expect(date!.toISOString()).toBe('2026-10-20T12:00:00.000Z');
	});

	it('falls back to Package stage startedAt when Package stage is in progress', () => {
		const date = resolveBatchLabelDate({
			brewDate: '2026-10-01',
			completedAt: null,
			stageHistory: [
				{
					id: 'sh-1',
					batchId: 'b-1',
					stage: 'Package',
					status: 'InProgress',
					startedAt: '2026-10-19T10:00:00Z',
					completedAt: null
				}
			]
		});

		expect(date).not.toBeNull();
		expect(date!.toISOString()).toBe('2026-10-19T10:00:00.000Z');
	});

	it('falls back to brewDate when the batch has not been packaged or finished yet', () => {
		const date = resolveBatchLabelDate({
			brewDate: '2026-10-01',
			completedAt: null,
			stageHistory: [
				{
					id: 'sh-1',
					batchId: 'b-1',
					stage: 'Ferment',
					status: 'InProgress',
					startedAt: '2026-10-02T08:00:00Z',
					completedAt: null
				}
			]
		});

		expect(date).not.toBeNull();
		expect(date!.toISOString().startsWith('2026-10-01')).toBe(true);
	});

	it('formats date using locale and returns empty string for null batch', () => {
		expect(formatBatchLabelDate(null)).toBe('');
		expect(formatBatchLabelDate(undefined)).toBe('');

		const formatted = formatBatchLabelDate(
			{
				brewDate: '2026-10-01',
				completedAt: '2026-10-21T15:30:00Z',
				stageHistory: []
			},
			'en-US'
		);
		expect(formatted).toContain('2026');
		expect(formatted).toContain('21');
	});
});
