# -*- coding: utf-8 -*-
"""
AbSelectBaker addon package.

Zip this AbSelectBaker folder and drag-and-drop the zip file into Blender to
install the addon.
"""
import importlib

from . import AbSelectBaker


bl_info = {
    "name": "Bake Transfer With Cage",
    "author": "deathponta",
    "version": (1, 1, 9),
    "blender": (5, 1, 1),
    "location": "View3D > Sidebar > Tool > AbSelectBaker",
    "description": "Bake appearance from source mesh to target mesh using cage, while temporarily aligning positions.",
    "category": "Object",
}


def register():
    importlib.reload(AbSelectBaker)
    AbSelectBaker.register()


def unregister():
    AbSelectBaker.unregister()
