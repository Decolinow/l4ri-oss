import { useEffect, useState } from 'react';
import { Select } from 'antd';
import { useAuth } from '../../app/AuthContext';
import { useFrontendHost } from '../../app/frontend/frontendHostContext';
import { LariFormField as FormField } from '../../design-system/components';

/** The scope of a collection or agent, chosen among what the host offers. Draws nothing when no module offers scopes. */
export function KnowledgeScopeField({ value, onChange, forCollection = false }: {
  value: string;
  onChange: (value: string) => void;
  /** The scope is a collection's: the help then says what the chosen scope does to it. */
  forCollection?: boolean;
}) {
  const { registry, context } = useFrontendHost();
  const { apiFetch } = useAuth();
  const source = registry?.getKnowledgeScopeSource(context);
  const [options, setOptions] = useState<readonly { value: string; label: string }[]>([]);

  useEffect(() => {
    let active = true;
    source?.load(apiFetch).then((loaded) => { if (active) setOptions(loaded); }).catch(() => undefined);
    return () => { active = false; };
  }, [source, apiFetch]);

  if (!source) return null;
  // A stored scope the list does not hold (an archived one, or a list that failed to load) stays selected.
  const known = value === '' || options.some((option) => option.value === value);
  const chosen = options.find((option) => option.value === value)?.label ?? value;
  const hint = (forCollection && source.collectionHint?.(value, chosen)) || source.hint;
  return (
    <FormField label={source.label} span={2} hint={hint}>
      <Select
        aria-label={source.label}
        virtual={false}
        className="lari-form-control lari-form-control--full-width"
        value={value}
        options={[{ value: '', label: source.sharedLabel }, ...options, ...(known ? [] : [{ value, label: value }])]}
        onChange={onChange}
      />
    </FormField>
  );
}
