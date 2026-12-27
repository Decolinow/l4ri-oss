import { Button, Flex } from 'antd';
import { t } from '../../i18n';

export interface LariLoadMoreButtonProps {
  /** The cursor the server returned for the next page; the control is shown only while it is set. */
  cursor: string | null | undefined;
  loading: boolean;
  onClick: () => void;
  label?: string;
}

/** The control that follows the `nextCursor` of a paged list: shown only while more rows remain, with a 44 px touch target. */
export function LariLoadMoreButton({ cursor, loading, onClick, label = t('Load more') }: LariLoadMoreButtonProps) {
  if (!cursor) return null;
  return (
    <Flex justify="center">
      <Button className="lari-load-more" loading={loading} onClick={onClick}>{label}</Button>
    </Flex>
  );
}
