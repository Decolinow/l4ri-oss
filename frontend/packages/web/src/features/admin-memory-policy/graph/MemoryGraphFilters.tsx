import React from 'react';
import { Checkbox, Flex, Input, InputNumber, Segmented, Select } from 'antd';
import './memoryGraph.css';
import { LariUserFilterSelect } from '../../../design-system/components/LariUserFilterSelect';
import type { UserAccessProfile } from '../../../types';
import type { MemoryGraphFilters, MemoryGraphMode } from './memoryGraphTypes';

/** The entity types of the built-in vocabulary (the host can extend it; an extended type is still reachable through the API). */
const ENTITY_TYPES = ['person', 'organization', 'place', 'product', 'technology', 'project', 'event'];

/** The controls of the graph. The user picker appears only for a person who may read other users' graphs. */
export default function MemoryGraphFiltersBar({
  filters,
  onChange,
  canPickUser,
  users,
}: {
  filters: MemoryGraphFilters;
  onChange: (next: MemoryGraphFilters) => void;
  canPickUser: boolean;
  users?: UserAccessProfile[];
}) {
  const set = <K extends keyof MemoryGraphFilters>(key: K, value: MemoryGraphFilters[K]) => onChange({ ...filters, [key]: value });
  return (
    <Flex gap="small" wrap align="center">
      <Segmented<MemoryGraphMode>
        aria-label="Graph mode"
        value={filters.mode}
        onChange={(mode) => set('mode', mode)}
        options={[
          { value: 'map', label: 'Memory map' },
          { value: 'entities', label: 'Entities and relations' },
        ]}
      />
      {canPickUser ? (
        <LariUserFilterSelect
          value={filters.userId}
          onChange={(value) => set('userId', value)}
          onCommit={(value) => set('userId', value)}
          users={users}
          placeholder="Your own graph"
          aria-label="Show the graph of a user"
        />
      ) : null}
      <Input
        allowClear
        aria-label="Filter by category"
        placeholder="Category"
        className="lari-memory-graph__filter--category"
        value={filters.category}
        onChange={(event) => set('category', event.target.value)}
      />
      <Input
        allowClear
        aria-label="Filter by tags"
        placeholder="Tags (comma separated)"
        className="lari-memory-graph__filter--tags"
        value={filters.tags}
        onChange={(event) => set('tags', event.target.value)}
      />
      <Input
        allowClear
        aria-label="Search the graph"
        placeholder="Search"
        className="lari-memory-graph__filter--search"
        maxLength={100}
        value={filters.q}
        onChange={(event) => set('q', event.target.value)}
      />
      {filters.mode === 'entities' ? (
        <>
          <Select
            allowClear
            aria-label="Filter by entity type"
            placeholder="Entity type"
            className="lari-memory-graph__filter--entity-type"
            value={filters.entityType || undefined}
            onChange={(value) => set('entityType', value ?? '')}
            options={ENTITY_TYPES.map((type) => ({ value: type, label: type }))}
          />
          <InputNumber
            aria-label="Minimum confidence"
            placeholder="Min. confidence"
            min={0}
            max={1}
            step={0.1}
            value={filters.minConfidence}
            onChange={(value) => set('minConfidence', typeof value === 'number' ? value : null)}
          />
          <Checkbox checked={filters.verifiedOnly} onChange={(event) => set('verifiedOnly', event.target.checked)}>
            Checked relations only
          </Checkbox>
        </>
      ) : null}
    </Flex>
  );
}
