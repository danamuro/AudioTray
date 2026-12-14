# 🎵 AudioTray

> Control de volumen rápido, widget multimedia en la barra de tareas e integración nativa con Spotify en el System Tray de Windows.

AudioTray es una utilidad ligera para Windows que te permite visualizar la reproducción actual, gestionar el volumen con la rueda del ratón en la bandeja del sistema y sincronizar "Me gusta" directamente con Spotify.

---

## ✨ Características

- 🎚️ **Control de volumen**: Ajusta el volumen del sistema deslizando o usando la rueda del ratón sobre el icono en la bandeja del sistema.
- 🎧 **Widget en la barra de tareas**: Muestra título, artista y controles multimedia (Play/Pause, Anterior, Siguiente) flotantes.
- 💚 **Integración con Spotify**: Da o quita "Me gusta" (Heart) en tiempo real a la canción que esté sonando en Spotify.
- 🚀 **Autocontenido**: No requiere instalación de runtimes externos en la versión Release.
- 🔒 **100% Privado y Seguro**: Tus credenciales y tokens nunca salen de tu equipo ni se almacenan en la nube; se guardan en tu `%AppData%` local.

---

## 📥 Descarga e Instalación

1. Ve a la sección de **[Releases](../../releases)** del repositorio.
2. Descarga la última versión (`AudioTray-win-x64.zip` incluye la app y los accesos rápidos para activar o desactivar el inicio automático; `AudioTray.exe` es solo la app).
3. Extrae el ZIP y ejecuta `AudioTray.exe` una vez. AudioTray se configura para iniciar con tu usuario de Windows y usa la ruta actual del ejecutable. Repite este primer inicio en cada PC donde clones o extraigas la app. Para desactivar el inicio automático, ejecuta `Desinstalar_Inicio_Automatico.bat`.

En la carpeta del repositorio, los accesos rápidos `.bat` están en la raíz y el código de la aplicación está dentro de `AudioTray`. En una copia clonada, ejecuta `Compilar_e_Iniciar.bat`; al abrirse, la aplicación configura el inicio automático para ese usuario de Windows. `Instalar_Inicio_Automatico.bat` vuelve a habilitarlo si lo desactivaste.

---

## 🔑 Configuración de Spotify (Paso a Paso)

Para proteger tu privacidad y permitir que **cualquier persona use la app con su propia cuenta**, AudioTray utiliza la API oficial de Spotify mediante credenciales propias por usuario.

Configurarlo toma menos de **2 minutos** y es completamente gratis:

### 1. Crear tu aplicación en Spotify Developer
1. Inicia sesión con tu cuenta de Spotify en el [Spotify Developer Dashboard](https://developer.spotify.com/dashboard).
2. Haz clic en el botón **Create App**.
3. Rellena los datos básicos:
   - **App name**: `AudioTray` (o el nombre que quieras).
   - **App description**: `Control multimedia para Windows`.
   - **Redirect URIs**: Añade exactamente esta dirección:
     ```text
     http://127.0.0.1:5000/callback
     ```
   - En *Which API/SDKs are you planning to use?*, marca **Web API**.
4. Acepta los términos y haz clic en **Save**.

### 2. Obtener tus credenciales
1. Dentro de tu app en el dashboard, haz clic en **Settings**.
2. Verás tu **Client ID**.
3. Haz clic en **View client secret** para ver tu **Client Secret**.

### 3. Conectar en AudioTray
1. Abre **AudioTray**.
2. Haz clic derecho sobre el icono en la bandeja del sistema (System Tray) y selecciona **Configuración** (o rueda de engranaje).
3. Ve a la pestaña o sección de **Spotify**.
4. Pega tu **Client ID** y tu **Client Secret**.
5. Haz clic en **Conectar con Spotify**.
6. Se abrirá una pestaña en tu navegador solicitando autorización. Haz clic en **Aceptar**.
7. ¡Listo! Verás el mensaje de conexión exitosa y ya podrás dar "Me gusta" a tus canciones directamente desde la barra de tareas o la ventana flotante.

---

## 🛠️ Compilación Manual

Si deseas compilar el código fuente por tu cuenta:

### Requisitos:
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Windows 10 versión 19041.0 o superior / Windows 11

### Comandos:
```bash
# Clonar el repositorio
git clone https://github.com/TU_USUARIO/AudioTray.git
cd AudioTray

# Compilar release autocontenido
dotnet publish AudioTray/AudioTray.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o ./AudioTray/publish
```

---

## 📄 Licencia

Distribuido bajo la Licencia MIT. Consulta `LICENSE` para más información.
