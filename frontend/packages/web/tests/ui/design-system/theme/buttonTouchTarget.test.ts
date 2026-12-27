import { describe, expect, test } from 'vitest';
import { declarations } from './cssRules';

describe('buttons on a touch screen', () => {
  test('every antd button takes the tap target on touch or a narrow window, with no specificity to fight', () => {
    expect(declarations(':where(.ant-btn)', '(pointer: coarse), (max-width: 768px)')['min-height']).toBe('var(--lari-touch-target)');
  });
});
