import React from 'react';
import { createRoot } from 'react-dom/client';
import { LariApplication, coreFrontendModules } from '@lari/web/app';
import 'antd/dist/reset.css';
import '@lari/web/styles.css';

const rootElement = document.getElementById('root');
if (!rootElement) throw new Error('The OSS frontend root element is missing.');

createRoot(rootElement).render(<LariApplication modules={coreFrontendModules} />);
