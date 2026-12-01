# Xuper TV para Windows ⭐

Cliente de escritorio **nativo** del servicio Xuper para Windows — sin emulador,
sin dependencias de Android. Catálogo completo, reproducción VOD, TV en vivo,
salas para ver con amigos y más.

> Si te sirve o te gusta el proyecto, **dejale una estrella ⭐** —
> ayuda un montón a que siga creciendo.

## Características

- **Catálogo completo** del portal: películas, series, kids, anime — con buscador,
  explorar por género y secciones dinámicas.
- **Reproductor propio** (libVLC): pantalla completa, mini-player en la ficha,
  seek por barra o ±10 s, formatos de imagen, pistas de audio y subtítulos.
- **Seguir viendo**: guarda tu posición por episodio/película, botón
  "Continuar · T4 E3 · 23:45", barra de progreso en cada card, episodio
  siguiente automático e historial.
- **Ver con amigos**: salas sincronizadas (play/pausa/seek del anfitrión para
  todos) con TLS + invitación por link. UPnP intenta abrir el puerto del router
  solo para amigos en otras redes.
- **Miniaturas reales**: cada episodio muestra un fotograma capturado de la mitad
  del video.
- **Control parental** con PIN y sesiones bloqueadas.
- **TV en vivo**: los canales FTA se resuelven contra `public_tv.json`
  (editable, se recarga en caliente).
- **Sesión autónoma**: bootstrap propio (NoFace → snToken → v8/active) —
  no necesita sesión importada del APK.

## Requisitos

- Windows 10/11 x64
- [.NET 8 SDK](https://dotnet.microsoft.com/download) para compilar
- (Opcional) [NSIS 3](https://nsis.sourceforge.io/) para generar el instalador

## Build

```
dotnet build XuperPC.sln
dotnet publish XuperApp -c Release -o publish
```

El ejecutable queda en `publish\XuperApp.exe` (portable — no instala nada).

### Instalador (opcional)

```
.\Installer\Build-Installer.ps1 -NsisCompiler "C:\Program Files (x86)\NSIS\makensis.exe"
```

Genera `dist\XuperTV-Instalador-x64.exe` (self-contained, sin .NET requerido).

## Estructura

| Proyecto | Qué es |
|---|---|
| `XuperApp` | App WPF — UI, player, catálogo, salas |
| `XuperCore` | Protocolo del portal: auth, codec, CDNs, resolvers |
| `XuperCli` | Consola para probar endpoints sin la UI |
| `XuperCore.Tests` | Tests del codec |
| `Installer` | Script NSIS del instalador |

## Notas

- La TV en vivo **premium** del APK original es P2P vía SDK nativo ARM — no tiene
  equivalente en PC; la app usa señales FTA de `public_tv.json` como fallback.
- Datos locales en `%LocalAppData%\XuperPC\`: sesión, progreso, cachés, logs.

## Licencia

Proyecto educativo / uso personal. No afiliado al proveedor del servicio.
