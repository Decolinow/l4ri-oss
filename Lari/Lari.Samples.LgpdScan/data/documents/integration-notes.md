# Integration notes (synthetic example)

## Supplier

Supplier: Exemplo Fornecedora Ltda, CNPJ 12.345.678/0001-00.

Contact: contato@example.org

## Deployment

The service reads its settings from the environment. A developer left this in a script:

// owner: build-bot@example.org
Authorization: Bearer lari_demo_token_0000000000000000

The database connection string is Server=db.example.test;User Id=demo;Password=lari_demo_key_0000000000000000;

Version 1.2.3.4-5 of the importer is installed.