<img src="src/DupRemover.App/Assets/AppIcon.png" width="64" alt="Icono de Eliminador de archivos duplicados" align="right" />

# Eliminador de archivos duplicados

[English](README.md) · **Español**

Una aplicación de escritorio para Windows que encuentra archivos duplicados y elimina las copias sobrantes de forma segura.
Hecha con C# / .NET 10 y WinUI 3 (Windows App SDK 2.7), sin empaquetar y autocontenida.

## Funciones

- **Elige qué analizar**: un árbol de carpetas con casillas de tres estados: carpetas especiales (Escritorio, Documentos, Descargas, Imágenes, en su ubicación real, incluida la redirección de OneDrive), unidades fijas y luego unidades extraíbles. Cada carpeta marcada es un origen; al desmarcar una subcarpeta se excluye. Las unidades que conectas o desconectas aparecen y desaparecen solas.
- **Compara lo que importa**: cualquier combinación de nombre, extensión, tamaño y contenido (SHA-1, 160 bits). El contenido solo se calcula para los archivos que ya coinciden en todo lo demás.
- **Alcance de la comparación**: entre todos los orígenes, o solo dentro de cada origen.
- **Filtros**: tamaño mínimo y máximo, incluir o excluir extensiones, omitir archivos ocultos y del sistema.
- **Análisis en segundo plano**: progreso, cancelación y un sonido al terminar (se puede silenciar). Los archivos que no se pudieron comparar (bloqueados, acceso denegado, solo en la nube, vínculos, vínculos físicos…) aparecen con el motivo en la pestaña *Archivos omitidos*. Admite rutas largas.
- **Resultados**: grupos de duplicados con ruta, tamaño, fecha de modificación y SHA-1; con clic derecho puedes abrir la carpeta que contiene el archivo o copiar la ruta.
- **Combinar en BASE**: elige una carpeta BASE como única fuente de verdad y numera las demás carpetas (2, 3, … N):
  - un archivo que ya está en BASE (mismo SHA-1, en cualquier lugar de BASE) se elimina de la otra carpeta;
  - un archivo que aún no está en BASE se mueve a BASE en la misma ruta relativa (se renombra `nombre (2).ext` si un archivo distinto ya tiene ese nombre);
  - cada carpeta numerada se elimina cuando queda vacía.

  Las carpetas pueden estar fuera de BASE o dentro de ella (por ejemplo, BASE `D:\Music` y la carpeta `D:\Music\Music`). Un diagrama de flujo y una matriz de presencia muestran qué va a dónde, y **Vista previa** cuenta los archivos nuevos y las copias que ya están en BASE antes de cambiar nada.
- **Inglés y español**: cambia cuando quieras con el botón **English | Español** de la barra de título. La elección se recuerda; la primera vez, la aplicación usa el idioma de pantalla de Windows. Los números, las fechas y el registro de combinación siguen el idioma.
- **Acceso directo en el escritorio**: al iniciar, la aplicación ofrece crear un acceso directo a sí misma en el escritorio (con la opción "No volver a preguntar").

## Seguridad

- Nunca se elimina ni se sobrescribe nada fuera de las carpetas combinadas. No se pueden combinar la propia BASE, las carpetas que contienen BASE ni la raíz de una unidad.
- Los archivos eliminados van a la **Papelera de reciclaje**. Los que no pueden ir allí (unidades extraíbles o FAT/exFAT, papelera desactivada, archivo demasiado grande, ruta de 260 caracteres o más) se muestran aparte y solo se eliminan de forma permanente tras una segunda confirmación.
- Cada archivo se **vuelve a comprobar justo antes de eliminarlo**: debe seguir existiendo, seguir coincidiendo con su copia en BASE (tamaño y SHA-1), no ser el mismo archivo físico y no tener vínculos físicos ni ser un vínculo simbólico.
- Al mover a otra unidad, el archivo se copia, se verifica el SHA-1 de la copia y solo entonces se quita el original.
- Cada archivo movido, eliminado, omitido o fallido queda en un registro (`DupRemover_<fecha>_<hora>.txt`) en la carpeta de la aplicación. Si no se puede escribir en esa carpeta, la combinación se bloquea.

## Descarga

Descarga `DupRemover-<versión>-win-x64.zip` desde la página de [Releases](https://github.com/marianoliceaga/RemoveFilesDups/releases). Es una versión portátil: descomprímela en una carpeta donde tu cuenta pueda escribir (no en `Archivos de programa`) y ejecuta `DupRemover.exe`. No se instala nada. Junto a cada zip hay un archivo `.sha256` para comprobar la descarga:

```powershell
(Get-FileHash .\DupRemover-1.0.0-win-x64.zip -Algorithm SHA256).Hash
```

## Requisitos

- Windows 10 versión 1809 o posterior, o Windows 11 (x64).
- Para compilar: el [SDK de .NET 10](https://dotnet.microsoft.com/download). La aplicación publicada es autocontenida: no hace falta instalar .NET ni el runtime de Windows App SDK.

## Compilar, probar, ejecutar

```powershell
dotnet build DupRemover.slnx
```

```powershell
dotnet test tests\DupRemover.Core.Tests
```

```powershell
.\src\DupRemover.App\bin\Debug\net10.0-windows10.0.19041.0\win-x64\DupRemover.exe
```

Para generar una carpeta que puedes copiar a cualquier lugar (unos 230 MB, autocontenida):

```powershell
dotnet publish src\DupRemover.App -c Release -o publish
```

Coloca la carpeta publicada donde tu cuenta pueda escribir (no en `Program Files`): la aplicación guarda `settings.json` y sus registros de combinación junto a `DupRemover.exe`.

## Publicar una versión

El [flujo de trabajo Release](.github/workflows/release.yml) ejecuta las pruebas, publica la versión portátil con el número de versión grabado en `DupRemover.exe` (Explorador > Propiedades > Detalles), la comprime, calcula su SHA-256 y publica una GitHub Release con ambos archivos y notas generadas a partir de los commits. Se inicia al subir una etiqueta:

```powershell
git tag v1.0.0
```

```powershell
git push origin v1.0.0
```

o desde **Actions > Release > Run workflow**, escribiendo la versión (p. ej. `1.0.0`); en ese caso la etiqueta se crea en el commit que se compiló. Las versiones deben tener la forma `1.2.3`.

El `nuget.config` del repositorio apunta a nuget.org, así que la restauración funciona aunque tu equipo no tenga orígenes de NuGet configurados.

## Estructura del proyecto

| Ruta | Contenido |
| --- | --- |
| `src/DupRemover.App` | Aplicación WinUI 3: ventana principal, pantalla de combinación, barra de título, ayudante de traducción para XAML (`Tr`) |
| `src/DupRemover.Core` | Análisis, búsqueda de duplicados, motor de combinación en BASE, política de la Papelera, comprobaciones, configuración, accesos directos, traducciones (`Localization/`) |
| `tests/DupRemover.Core.Tests` | Pruebas xUnit de la biblioteca principal |
| `tools/make-icon.ps1` | Vuelve a generar `Assets/DupRemover.ico` y `AppIcon.png` (ejecútalo con Windows PowerShell 5.1) |

## Agregar o cambiar textos

Todos los textos visibles están en `src/DupRemover.Core/Localization/Strings.cs`, cada uno en inglés y en español. El código usa `Loc.T("Clave")` / `Loc.F("Clave", args)`; el XAML usa `local:Tr.Text="Clave"` (también `Tr.Content`, `Tr.Placeholder`, `Tr.Tip`). Las pruebas fallan si a una clave usada en el código le falta una traducción, si una traducción no se usa o si los dos idiomas usan marcadores distintos.

## Licencia

[MIT](LICENSE)
