from django.apps import AppConfig


class EgxMayanOverlayConfig(AppConfig):
    name = 'egx_mayan_overlay'
    verbose_name = 'EGX Genesis overlay'
    # Mayan's MayanAppDirectoriesFinder only collects static files for apps that opt in.
    has_static_media = True
