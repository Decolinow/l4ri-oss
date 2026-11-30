import type { ReactNode } from 'react';
import { Avatar, Flex, Typography } from 'antd';

export interface LariTableTitleProps {
  icon?: ReactNode;
  title: ReactNode;
  description?: ReactNode;
}

/** Compact AntD cell layout for a title plus supporting text in data tables. */
export function LariTableTitle({ icon, title, description }: LariTableTitleProps) {
  return (
    <Flex align="center" gap={12} className="lari-table-title lari-u-min-width-0">
      {icon ? <Avatar shape="square" size={32} icon={icon} className="lari-u-flex-0-0-auto" /> : null}
      <Flex vertical gap={2} className="lari-table-title__text lari-u-min-width-0">
        <Typography.Text strong ellipsis>{title}</Typography.Text>
        {description && <Typography.Text type="secondary" ellipsis>{description}</Typography.Text>}
      </Flex>
    </Flex>
  );
}
