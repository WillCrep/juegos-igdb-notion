# Arcadia Games: backend en Azure

Este repositorio conserva el despliegue existente de Azure Static Web Apps y su workflow de GitHub Actions. La API integrada se ha enfocado en autenticación, sincronización de bibliotecas y llamadas seguras a IGDB/Groq para el cliente Flutter de `arcadia_games`.

## Arquitectura

- Azure Static Web Apps Free sirve el contenido estático de `src`.
- El mismo deployment publica `api` como Azure Functions .NET isolated 8.
- Azure SQL contiene cuentas, sesiones y una copia JSON versionada por usuario.
- Flutter mantiene SQLite/Drift como almacenamiento local y sincroniza cambios al iniciar sesión, al modificar datos (con debounce), al volver a primer plano o manualmente.
- Cosmos DB no es necesario para la nueva API y no se consulta.

El cliente Flutter no se publica desde este workflow. Para que la app móvil/web se conecte a la API, compílala con `ARCADIA_API_BASE_URL` apuntando al hostname de esta Static Web App.

## Despliegue actual

Se mantiene sin cambios `.github/workflows/azure-static-web-apps-jolly-mud-018639f0f.yml`:

- `app_location: src`
- `api_location: api`
- API runtime: `dotnet-isolated:8.0`
- rama de despliegue: `main`

Los endpoints de Azure Functions integrados se publican bajo `/api/*` en el mismo hostname del sitio.

## Preparar Azure SQL

Ejecuta [`api/schema.sql`](./api/schema.sql) **una vez en la base Azure SQL existente**. Crea únicamente las tablas nuevas `ArcadiaUsers`, `ArcadiaSessions` y `ArcadiaLibraries`; no crea otra base ni borra las tablas antiguas. La API nueva no compila ni publica las funciones anteriores.

La tabla de biblioteca guarda una sola instantánea JSON por cuenta. Cada escritura valida `baseRevision` en una transacción serializable; una revisión antigua recibe HTTP 409 y no reemplaza los datos actuales.

## Application Settings

Configura estas variables en la configuración de la API integrada de Static Web Apps:

| Variable | Obligatoria | Uso |
| --- | --- | --- |
| `SQL_CONNECTION_STRING` | Sí | Conexión cifrada a Azure SQL. |
| `JWT_SIGNING_KEY` | Sí | Clave aleatoria de al menos 32 bytes para firmar y validar JWT en todas las instancias de Functions. |
| `IGDB_CLIENT_ID` | Para IGDB | Client ID guardado solo en el backend. |
| `IGDB_CLIENT_SECRET` | Para IGDB | Secreto guardado solo en el backend. |
| `GROQ_API_KEY` | Para IA | Clave guardada solo en el backend. |
| `GROQ_MODEL` | No | Modelo de Groq; predeterminado `llama-3.1-8b-instant`. |

No agregues estas credenciales al repositorio, al cliente Flutter ni a `--dart-define`. Rota las claves que anteriormente estuvieran incluidas en la app y guarda las nuevas solo en Application Settings o en secretos locales excluidos de Git.

Genera `JWT_SIGNING_KEY` con al menos 32 bytes aleatorios (por ejemplo, `openssl rand -base64 32`) y configura el mismo valor en todas las instancias de la API. Cambiarlo invalida los JWT emitidos anteriormente.

## API

Todas las rutas requieren HTTPS. Las rutas de cuenta son públicas; sincronización e IGDB requieren una sesión Arcadia (`Authorization: Bearer <token>` o `X-Arcadia-Session`). El escáner financiero usa `x-access-token` BNK. El proxy de Groq acepta una sesión Arcadia o un token BNK por `x-access-token`; basta con usar una de esas opciones.

### Cuenta

- `POST /api/auth/register` — `{ "email", "password", "displayName" }`; contraseña de 12 a 128 caracteres.
- `POST /api/auth/login` — `{ "email", "password" }`.
- `POST /api/auth/refresh` — `{ "refreshToken" }`; rota el refresh token y devuelve un JWT nuevo.
- `GET /api/auth/me` — datos de la cuenta autenticada.
- `POST /api/auth/logout` — revoca el refresh token actual; envía `{ "refreshToken" }` o autentica con el JWT de esa sesión.

Las contraseñas se guardan con PBKDF2-SHA256 y salt aleatorio. Login y registro devuelven un JWT de acceso válido por 7 días y un refresh token aleatorio. La API solo guarda el hash del refresh token: la vigencia máxima es de 30 días para Arcadia y 60 días para BNK. Cada renovación rota el refresh token y conserva el vencimiento máximo original.

Los clientes Arcadia pueden enviar el JWT con `Authorization: Bearer <token>` o mediante `X-Arcadia-Session`. BNK acepta `x-access-token` y `Authorization: Bearer`; `src/gastos.html` envía ambas cabeceras para mantener compatibilidad. Al vencer el JWT, el cliente envía el refresh token a su endpoint de renovación y reemplaza ambos tokens. Flutter debe guardar el refresh token en almacenamiento seguro del dispositivo.

Los tokens opacos emitidos antes de esta migración se aceptan hasta su vencimiento para no cerrar sesiones al desplegar; mientras se usen, su validación todavía consulta SQL. Los nuevos JWT se validan localmente, sin consultar SQL para autenticación.

Cerrar sesión revoca el refresh token; un access JWT ya emitido puede seguir siendo válido hasta su vencimiento (máximo 7 días), porque su validación no consulta una lista de revocación en SQL.

### BNK

- `POST /api/bnk/auth/register` y `POST /api/bnk/auth/login` — devuelven `token` (JWT de 7 días) y `refreshToken`.
- `POST /api/bnk/auth/refresh` — `{ "refreshToken" }`; rota el refresh token y devuelve un JWT nuevo.
- `POST /api/bnk/auth/logout` — `{ "refreshToken" }`; revoca la sesión de renovación.

`src/gastos.html` guarda ambos tokens en `localStorage` y renueva automáticamente el JWT después de un 401. Al ser JSON accesible desde JavaScript, el refresh token queda expuesto ante una vulnerabilidad XSS; Flutter debe usar almacenamiento seguro y no `localStorage`.

### Sincronización

- `GET /api/sync/snapshot` — devuelve `revision`, `snapshot` y `updatedAt`.
- `PUT /api/sync/snapshot` — recibe `{ "baseRevision": n, "snapshot": { "schemaVersion": 1, ... } }`.

El cliente combina cambios independientes entre la última base común, el dispositivo y la nube. Si ambos modificaron el mismo registro/campo, presenta la elección; hasta entonces no sube una revisión que sobrescriba a la otra. El payload máximo es 2 MB.

### Proveedores externos

- `POST /api/igdb/query` — recibe `{ "endpoint": "games|collections|franchises", "query": "..." }`.
- `POST /api/groq/chat/completions` — proxy autenticado con `x-access-token` BNK **o** con `Authorization: Bearer <token>` / `X-Arcadia-Session`; solo se valida una vía por solicitud. El modelo está fijado en el backend y hay límites de tamaño, tokens y solicitudes por usuario. Envía, por ejemplo, `{ "messages": [{ "role": "user", "content": "..." }] }`; devuelve la respuesta compatible con Groq chat completions.

## Desarrollo local

1. Restaura y compila la API:

   ```powershell
   cd api
   dotnet restore
   dotnet build
   ```

2. Usa `local.settings.json` ignorado por Git para las variables necesarias y ejecuta `func start`.
3. Compila Flutter indicando el hostname de Static Web Apps:

   ```powershell
   flutter run --dart-define=ARCADIA_API_BASE_URL=https://<tu-static-web-app>.azurestaticapps.net
   ```

El sitio estático sigue teniendo su ciclo de publicación habitual. El plan Free no cobra el alojamiento de los archivos estáticos dentro de sus cuotas; las funciones integradas y Azure SQL sí tienen límites propios. Revisa consumo y la opción de pausa/overage de Azure SQL antes de producción.
